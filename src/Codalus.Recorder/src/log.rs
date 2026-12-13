//! The hooks and what they write. Each thread writes its events into the chunk of the recording it
//! holds (`shared.rs`), through a thread-local pointer: no lock is taken on the recording path. The
//! mapper, called once a function as it is compiled, adds the function to the recording.
//!
//! An event is a 16-byte header (its kind, flags, its whole size, the function's index and the
//! clock), then its values. A value is a tag and its data:
//!
//! | Tag | Value | Data |
//! |---|---|---|
//! | 1 | bytes as they are | a byte count, the bytes (up to 16) |
//! | 2 | a null reference | none |
//! | 3 | an object | its method table, address and the GC count when it was seen |
//! | 4 | a string | its address, the GC count, its length, the characters kept and them (UTF-16) |
//! | 5 | a struct's bytes | a 2-byte count, the bytes (up to 256) |
//! | 6 | an array | its method table, address, the GC count and its length |
//! | 7 | not recorded | none |
//!
//! An object's address and the GC count it was seen at are its identity: two values are the same
//! object if both are equal (a GC between them may have moved it, which the companion can't tell).

use std::cell::Cell;
use std::collections::HashMap;
use std::ffi::c_void;
use std::mem::{size_of, MaybeUninit};
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::{Mutex, OnceLock};

use crate::info::{ArgumentInfo, ArgumentRange, Info, MAX_RANGES};
use crate::shared::{Recording, CHUNK_HEADER, CHUNK_SIZE};
use crate::sig::{self, Capture, Plan};
use crate::INFO;

pub const EVENT_ENTER: u8 = 1;
pub const EVENT_LEAVE: u8 = 2;
pub const EVENT_UNWIND: u8 = 3;
pub const EVENT_THROW: u8 = 4;
pub const EVENT_TAILCALL: u8 = 5;
pub const EVENT_CATCH: u8 = 6;

/// An event's flag: its values were read through the runtime with no signature to go by, as bytes.
const FLAG_RAW: u8 = 1;
/// An event's flag: the buffer was full, so its last values are missing.
const FLAG_CUT: u8 = 2;

const MAX_EVENT: usize = 4096;
const MAX_RAW: usize = 16;
const MAX_STRUCT: usize = 256;

const TAG_RAW: u8 = 1;
const TAG_NULL: u8 = 2;
const TAG_OBJECT: u8 = 3;
const TAG_STRING: u8 = 4;
const TAG_STRUCT: u8 = 5;
const TAG_ARRAY: u8 = 6;
const TAG_MISSING: u8 = 7;

struct Settings {
    /// The modules recorded, by file name without the extension, in lower case
    /// (`CODALUS_RECORDER_MODULES`).
    modules: Vec<String>,
    /// The most characters kept of a string (`CODALUS_RECORDER_STRING_CHARS`).
    string_chars: usize,
}

static SETTINGS: OnceLock<Settings> = OnceLock::new();
static RECORDING: OnceLock<Recording> = OnceLock::new();

/// Each module the mapper saw: its offset in the recording if it is recorded.
static MODULES: Mutex<Option<HashMap<usize, Option<u32>>>> = Mutex::new(None);

/// Where a string's length and characters are, from the start of the object.
static STRING_LENGTH_AT: AtomicU32 = AtomicU32::new(8);
static STRING_CHARS_AT: AtomicU32 = AtomicU32::new(12);

static VALUES: AtomicBool = AtomicBool::new(true);

/// Whether each call's layout is read through the runtime as well and compared with the first
/// call's (`CODALUS_RECORDER_VERIFY=1`): the tests' proof that the cached layouts hold on each
/// platform.
static VERIFY: AtomicBool = AtomicBool::new(false);

/// Reads the settings and creates the recording. False when there is nowhere to record to
/// (`CODALUS_RECORDER_LOG` unset, or the file can't be made).
pub fn configure(info: Info) -> bool {
    let modules = std::env::var("CODALUS_RECORDER_MODULES")
        .unwrap_or_default()
        .split([';', ':'])
        .map(|m| m.trim().to_lowercase())
        .filter(|m| !m.is_empty())
        .collect();
    let number = |name: &str, default: usize| {
        std::env::var(name).ok().and_then(|v| v.trim().parse::<usize>().ok()).unwrap_or(default)
    };
    let megabytes = number("CODALUS_RECORDER_SIZE_MB", 64);
    let string_chars = number("CODALUS_RECORDER_STRING_CHARS", 256).clamp(0, 1024);
    VALUES.store(
        std::env::var("CODALUS_RECORDER_VALUES").map_or(true, |v| v.trim() != "0"),
        Ordering::Relaxed,
    );
    VERIFY.store(
        std::env::var("CODALUS_RECORDER_VERIFY").is_ok_and(|v| v.trim() == "1"),
        Ordering::Relaxed,
    );
    let _ = SETTINGS.set(Settings { modules, string_chars });
    if let Some((length, chars)) = unsafe { info.string_layout() } {
        STRING_LENGTH_AT.store(length, Ordering::Relaxed);
        STRING_CHARS_AT.store(chars, Ordering::Relaxed);
    }

    let Some(path) = std::env::var("CODALUS_RECORDER_LOG").ok().filter(|p| !p.is_empty()) else {
        return false;
    };

    match Recording::create(&path, megabytes.clamp(1, 4096) << 20) {
        Some(recording) => RECORDING.set(recording).is_ok(),
        None => false,
    }
}

pub fn values() -> bool {
    VALUES.load(Ordering::Relaxed)
}

pub fn note(text: &str) {
    if let Some(recording) = RECORDING.get() {
        recording.note(text);
    }
}

pub fn gc_started() {
    if let Some(recording) = RECORDING.get() {
        recording.gc_started();
    }
}

#[derive(Clone, Copy)]
struct Frame {
    id: usize,
    index: u32,
}

struct ThreadState {
    thread: u64,
    chunk: *mut u8,
    used: usize,
    /// The hooked frames on this thread, innermost last: an unwinding frame is popped only if it is
    /// one of them.
    frames: Vec<Frame>,
    /// The frame the exception's unwind entered last, popped when the unwind leaves it.
    unwinding: Option<usize>,
}

impl ThreadState {
    /// Writes an event; dropped (and counted) when no chunk can be had. `depth` is how many recorded
    /// calls the thread was in before the event (a chunk's first event says where its calls start).
    #[inline(always)]
    fn write(&mut self, event: &[u8], depth: usize) {
        if self.chunk.is_null() || self.used + event.len() > CHUNK_SIZE {
            if !self.chunk.is_null() {
                Recording::release_chunk(self.chunk);
            }

            let Some(recording) = RECORDING.get() else {
                return;
            };

            self.chunk =
                recording.take_chunk(self.thread, depth as u32).unwrap_or(std::ptr::null_mut());
            self.used = CHUNK_HEADER;
            if self.chunk.is_null() {
                return;
            }
        }

        // SAFETY: the chunk is this thread's, and the event fits in it.
        unsafe {
            std::ptr::copy_nonoverlapping(event.as_ptr(), self.chunk.add(self.used), event.len());
        }
        self.used += event.len();
        Recording::set_used(self.chunk, self.used as u32);
    }
}

/// Gives the thread's chunk back when the thread ends, so another can take it.
struct Release;

impl Drop for Release {
    fn drop(&mut self) {
        let state = STATE.with(Cell::get);
        if !state.is_null() {
            // SAFETY: the thread's own state; the thread is ending.
            let state = unsafe { &mut *state };
            if !state.chunk.is_null() {
                Recording::release_chunk(state.chunk);
                state.chunk = std::ptr::null_mut();
            }
        }
    }
}

thread_local! {
    static STATE: Cell<*mut ThreadState> = const { Cell::new(std::ptr::null_mut()) };
    static RELEASE: Release = const { Release };
}

#[inline(always)]
fn state() -> &'static mut ThreadState {
    let state = STATE.with(Cell::get);
    if !state.is_null() {
        // SAFETY: only this thread uses its state, and the state is never freed.
        return unsafe { &mut *state };
    }

    new_state()
}

#[cold]
fn new_state() -> &'static mut ThreadState {
    let state = Box::leak(Box::new(ThreadState {
        thread: crate::shared::thread_id(),
        chunk: std::ptr::null_mut(),
        used: 0,
        frames: Vec::with_capacity(256),
        unwinding: None,
    }));
    STATE.with(|cell| cell.set(state));
    // Registers the release for the thread's end.
    RELEASE.with(|_| {});
    state
}

/// A clock that costs a few cycles to read: the time stamp counter on x64, the virtual counter on
/// arm64.
#[inline(always)]
pub fn ticks() -> u64 {
    #[cfg(target_arch = "x86_64")]
    {
        // SAFETY: every x64 processor has the time stamp counter.
        unsafe { core::arch::x86_64::_rdtsc() }
    }

    #[cfg(target_arch = "aarch64")]
    {
        let value: u64;
        // SAFETY: the virtual counter is readable from user mode on every OS the recorder is built
        // for.
        unsafe { core::arch::asm!("mrs {}, cntvct_el0", out(reg) value, options(nomem, nostack)) };
        value
    }

    #[cfg(not(any(target_arch = "x86_64", target_arch = "aarch64")))]
    {
        static START: OnceLock<std::time::Instant> = OnceLock::new();
        START.get_or_init(std::time::Instant::now).elapsed().as_nanos() as u64
    }
}

#[inline(always)]
fn info() -> Info {
    Info(INFO.load(Ordering::Relaxed))
}

/// A hooked function. The mapper hands its address to the runtime as the function's client ID, so
/// the hooks get it without a lookup.
struct Function {
    id: usize,
    /// Its index in the recording's functions.
    index: u32,
    /// What is captured of each argument and of the returned value; None when the signature
    /// couldn't be read (the values are then recorded as bytes).
    plan: Option<Plan>,
    /// Where the arguments are, learned at the first call: the runtime works them out from the
    /// signature on every `GetFunctionEnter3Info`, which costs more than the rest of the call. None
    /// when the runtime reported none.
    arguments: OnceLock<Option<Vec<(Place, u32)>>>,
    /// Where the returned value is, the same way.
    returned: OnceLock<Option<(Place, u32)>>,
    /// Whether the verify mode found a call whose layout differed from the first one's (it notes it
    /// once).
    mismatched: AtomicBool,
}

/// How far from the `COR_PRF_ELT_INFO` a range may be and still be taken for one at the same place
/// every call: the registers the runtime's hook stub spills and the stack arguments right above it.
/// A range farther away is read through the runtime every call.
const LAYOUT_WINDOW: isize = 1024;

/// Where a value is at each call, learned from where the runtime put it at the first.
#[derive(Clone, Copy, PartialEq, Debug)]
enum Place {
    /// At this offset from the hook's `COR_PRF_ELT_INFO`: a register the hook stub saved, or the
    /// stack above it.
    Fixed(isize),
    /// The `this` pointer, in the register (or home slot) the hook stub saved it in. The runtime
    /// reports it in a slot of its own that it fills only when asked (`pThis`).
    This,
    /// Read through the runtime every call: the runtime copied it into its scratch buffer, or it
    /// is the caller's copy somewhere in the caller's frame.
    Runtime,
}

/// The runtime's `PROFILE_PLATFORM_SPECIFIC_DATA`, the hook stub's saved registers (dotnet/runtime's
/// `vm/<arch>/asmconstants.h`, MIT): where the stub saved the first argument register, and the
/// scratch buffer `GetFunctionEnter3Info` and `GetFunctionLeave3Info` copy a struct passed in
/// registers into.
mod probe {
    /// `COR_PRF_ELT_INFO_INTERNAL`: the handle to the saved registers, then `pThis`.
    pub const THIS_SLOT: usize = 8;

    #[cfg(all(target_arch = "x86_64", not(windows)))]
    pub const FIRST_ARGUMENT: Option<usize> = Some(0x78); // rdi
    #[cfg(all(target_arch = "x86_64", not(windows)))]
    pub const BUFFER: Option<(usize, usize)> = Some((0xb0, 16 * 8));

    /// Windows x64: `this` is in its home slot, at the profiled method's stack pointer.
    #[cfg(all(target_arch = "x86_64", windows))]
    pub const PROFILED_STACK: usize = 0x20;
    #[cfg(all(target_arch = "x86_64", windows))]
    pub const FIRST_ARGUMENT: Option<usize> = None;
    #[cfg(all(target_arch = "x86_64", windows))]
    pub const BUFFER: Option<(usize, usize)> = None;

    #[cfg(target_arch = "aarch64")]
    pub const FIRST_ARGUMENT: Option<usize> = Some(24); // x0
    #[cfg(target_arch = "aarch64")]
    pub const BUFFER: Option<(usize, usize)> = Some((256, 64));

    #[cfg(not(any(target_arch = "x86_64", target_arch = "aarch64")))]
    pub const FIRST_ARGUMENT: Option<usize> = None;
    #[cfg(not(any(target_arch = "x86_64", target_arch = "aarch64")))]
    pub const BUFFER: Option<(usize, usize)> = None;
}

/// The hook stub's saved registers.
#[inline(always)]
unsafe fn handle(elt_info: usize) -> usize {
    *(elt_info as *const usize)
}

/// Where the `this` pointer is this call; None where the platform's rule isn't known.
#[inline(always)]
unsafe fn this_now(elt_info: usize) -> Option<usize> {
    #[cfg(all(target_arch = "x86_64", windows))]
    {
        Some(*((handle(elt_info) + probe::PROFILED_STACK) as *const usize))
    }

    #[cfg(not(all(target_arch = "x86_64", windows)))]
    {
        probe::FIRST_ARGUMENT.map(|offset| handle(elt_info) + offset)
    }
}

/// Where a range the runtime reported will be at the calls after this one.
///
/// A range in a register the hook stub saved, or on the stack above it, stays at the same offset.
/// One the runtime filled in for the question (`this`, a struct it copied into its buffer) holds
/// whatever the last question left there until it is asked again, and one the calling convention
/// passes by reference is the caller's copy, or the caller's buffer for the returned value,
/// somewhere in the caller's frame, so it moves with the caller (run 49052841124, Windows x64).
unsafe fn place(start: usize, length: u32, elt_info: usize, returned: bool) -> Place {
    if start == elt_info + probe::THIS_SLOT {
        return if this_now(elt_info).is_some() { Place::This } else { Place::Runtime };
    }

    if let Some((offset, size)) = probe::BUFFER {
        let buffer = handle(elt_info) + offset;
        if (buffer..buffer + size).contains(&start) {
            return Place::Runtime;
        }
    }

    if by_reference(length, returned) {
        return Place::Runtime;
    }

    let offset = (start as isize).wrapping_sub(elt_info as isize);
    if (-LAYOUT_WINDOW..LAYOUT_WINDOW).contains(&offset) {
        Place::Fixed(offset)
    } else {
        Place::Runtime
    }
}

/// Where a value at a learned place is this call; None when it must be read through the runtime.
#[inline(always)]
unsafe fn locate(place: Place, elt_info: usize) -> Option<usize> {
    match place {
        Place::Fixed(offset) => Some(elt_info.wrapping_add_signed(offset)),
        Place::This => this_now(elt_info),
        Place::Runtime => None,
    }
}

/// Whether two ranges hold the same bytes: the verify mode's check that a learned place holds what
/// the runtime reports.
unsafe fn same_bytes(a: usize, b: usize, length: u32) -> bool {
    let length = (length as usize).min(MAX_STRUCT);
    std::slice::from_raw_parts(a as *const u8, length)
        == std::slice::from_raw_parts(b as *const u8, length)
}

/// FunctionIDMapper2: whether a function's calls are hooked, decided once as it is compiled, by its
/// module. A hooked function's client ID is its `Function`.
pub unsafe extern "system" fn map_function(
    function: usize,
    _client_data: *mut c_void,
    hook: *mut i32,
) -> usize {
    *hook = 0;
    let (Some(settings), Some(recording)) = (SETTINGS.get(), RECORDING.get()) else {
        return function;
    };

    let Some((module, token)) = info().function_info(function) else {
        return function;
    };

    let offset = {
        let mut modules = MODULES.lock().unwrap_or_else(|e| e.into_inner());
        *modules.get_or_insert_with(HashMap::new).entry(module).or_insert_with(|| {
            let path = info().module_path(module)?;
            let file = path.rsplit(['/', '\\']).next().unwrap_or(&path);
            let stem = file.rsplit_once('.').map_or(file, |(stem, _)| stem).to_lowercase();
            if !settings.modules.contains(&stem) {
                return None;
            }

            let offset = recording.add_module(&path);
            if offset.is_none() {
                recording.note(&format!("no room for module {path}: not recorded"));
            }

            offset
        })
    };

    let Some(offset) = offset else {
        return function;
    };

    let plan = info().metadata(function).and_then(|(metadata, _)| {
        let (class, signature) = metadata.method(token)?;
        let value_this =
            signature.first().is_some_and(|c| c & 0x20 != 0) && metadata.is_value_type(class);
        sig::plan(signature, value_this)
    });
    let index = recording.add_function(
        offset,
        token,
        plan.as_ref().map_or(0, |p| p.arguments.len() as u32),
        plan.as_ref().is_some_and(|p| p.returned.is_some()),
    );
    if index == 0 {
        return function;
    }

    *hook = 1;
    let record = Box::leak(Box::new(Function {
        id: function,
        index,
        plan,
        arguments: OnceLock::new(),
        returned: OnceLock::new(),
        mismatched: AtomicBool::new(false),
    }));
    record as *mut Function as usize
}

/// Whether the calling convention passes a value of this size by reference: a copy the caller
/// makes for an argument, the caller's buffer for a returned value. Leaning to yes costs only
/// speed.
fn by_reference(length: u32, returned: bool) -> bool {
    if cfg!(all(target_arch = "x86_64", windows)) {
        // Windows x64: every struct but those of 1, 2, 4 or 8 bytes, both ways.
        !matches!(length, 1 | 2 | 4 | 8)
    } else if cfg!(target_arch = "x86_64") {
        // System V: an argument is in registers or on the stack, by value; a returned value over
        // 16 bytes is in the caller's buffer.
        returned && length > 16
    } else if cfg!(target_arch = "aarch64") {
        // Arm64: over 16 bytes, both ways (an HFA of up to 32 bytes is in registers, but yes only
        // costs speed).
        length > 16
    } else {
        length as usize > size_of::<usize>()
    }
}

/// The arguments' ranges through the runtime, as absolute addresses.
unsafe fn arguments_now(
    function: usize,
    elt_info: usize,
    ranges: &mut [(usize, u32); MAX_RANGES],
) -> Option<usize> {
    let mut arguments: ArgumentInfo = std::mem::zeroed();
    if info().enter_arguments(function, elt_info, &mut arguments) < 0 {
        return None;
    }

    let count = (arguments.count as usize).min(MAX_RANGES);
    for (i, range) in arguments.ranges[..count].iter().enumerate() {
        ranges[i] = (range.start, range.length);
    }

    Some(count)
}

/// An event being built on the stack. Its buffer isn't zeroed (that alone cost more than the rest of
/// a short call's event): only the bytes up to `length` are ever written and read.
struct Event {
    bytes: [MaybeUninit<u8>; MAX_EVENT],
    length: usize,
}

impl Event {
    #[inline(always)]
    fn new(kind: u8, function: u32) -> Event {
        let mut event = Event { bytes: [const { MaybeUninit::uninit() }; MAX_EVENT], length: 0 };
        event.put(&[kind, 0, 0, 0]);
        event.put(&function.to_le_bytes());
        event.put(&ticks().to_le_bytes());
        event
    }

    #[inline(always)]
    fn room(&self) -> usize {
        MAX_EVENT - self.length
    }

    #[inline(always)]
    fn put(&mut self, bytes: &[u8]) {
        assert!(bytes.len() <= self.room());
        // SAFETY: the bytes fit, checked above.
        unsafe { self.put_from(bytes.as_ptr() as usize, bytes.len()) }
    }

    /// Copies `length` bytes from memory; the caller makes sure they fit.
    #[inline(always)]
    unsafe fn put_from(&mut self, from: usize, length: usize) {
        debug_assert!(length <= self.room());
        std::ptr::copy_nonoverlapping(
            from as *const u8,
            self.bytes.as_mut_ptr().add(self.length).cast::<u8>(),
            length,
        );
        self.length += length;
    }

    fn flag(&mut self, flag: u8) {
        // SAFETY: the header's bytes were written by `new`.
        unsafe { *self.bytes[1].assume_init_mut() |= flag };
    }

    #[inline(always)]
    fn finish(&mut self) -> &[u8] {
        // Each event starts 4-byte aligned, for the next one's header.
        let aligned = self.length.div_ceil(4) * 4;
        while self.length < aligned {
            self.bytes[self.length] = MaybeUninit::new(0);
            self.length += 1;
        }

        let size = (self.length as u16).to_le_bytes();
        self.bytes[2] = MaybeUninit::new(size[0]);
        self.bytes[3] = MaybeUninit::new(size[1]);
        // SAFETY: every byte up to `length` was written.
        unsafe { std::slice::from_raw_parts(self.bytes.as_ptr().cast::<u8>(), self.length) }
    }

    /// A value, captured as its plan says, from the range the runtime reported. False when it
    /// didn't fit (the event is then cut).
    #[inline(always)]
    unsafe fn value(&mut self, capture: Capture, start: usize, length: u32) -> bool {
        const POINTER: usize = size_of::<usize>();
        let reference = matches!(capture, Capture::Reference | Capture::String | Capture::Array);
        if start == 0 || (reference && length as usize != POINTER) {
            return self.raw(start, length);
        }

        match capture {
            Capture::Raw => self.raw(start, length),
            Capture::Struct => {
                let take = (length as usize).min(MAX_STRUCT);
                if self.room() < 3 + take {
                    return false;
                }

                self.put(&[TAG_STRUCT]);
                self.put(&(take as u16).to_le_bytes());
                self.put_from(start, take);
                true
            }
            _ => {
                let object = *(start as *const usize);
                if object == 0 {
                    if self.room() < 1 {
                        return false;
                    }

                    self.put(&[TAG_NULL]);
                    return true;
                }

                let gc = RECORDING.get().map_or(0, |r| r.gc_count());
                if capture == Capture::String {
                    let total = *((object + STRING_LENGTH_AT.load(Ordering::Relaxed) as usize)
                        as *const u32);
                    let wanted =
                        (total as usize).min(SETTINGS.get().map_or(256, |s| s.string_chars));
                    if self.room() < 19 {
                        return false;
                    }

                    let kept = wanted.min((self.room() - 19) / 2);
                    self.put(&[TAG_STRING]);
                    self.put(&(object as u64).to_le_bytes());
                    self.put(&gc.to_le_bytes());
                    self.put(&total.to_le_bytes());
                    self.put(&(kept as u16).to_le_bytes());
                    self.put_from(
                        object + STRING_CHARS_AT.load(Ordering::Relaxed) as usize,
                        kept * 2,
                    );
                    return true;
                }

                let array = capture == Capture::Array;
                if self.room() < 21 + if array { 8 } else { 0 } {
                    return false;
                }

                let method_table = *(object as *const usize);
                self.put(&[if array { TAG_ARRAY } else { TAG_OBJECT }]);
                self.put(&(method_table as u64).to_le_bytes());
                self.put(&(object as u64).to_le_bytes());
                self.put(&gc.to_le_bytes());
                if array {
                    // A one-dimensional array's length follows its method table.
                    let length = *((object + POINTER) as *const u32) as u64;
                    self.put(&length.to_le_bytes());
                }

                true
            }
        }
    }

    #[inline(always)]
    unsafe fn raw(&mut self, start: usize, length: u32) -> bool {
        if start == 0 {
            if self.room() < 1 {
                return false;
            }

            self.put(&[TAG_MISSING]);
            return true;
        }

        let take = (length as usize).min(MAX_RAW);
        if self.room() < 2 + take {
            return false;
        }

        self.put(&[TAG_RAW, take as u8]);
        self.put_from(start, take);
        true
    }
}

/// FunctionEnter3WithInfo: the call and its arguments.
pub unsafe extern "system" fn enter(client: usize, elt_info: usize) {
    let function = &*(client as *const Function);
    let state = state();
    state.frames.push(Frame { id: function.id, index: function.index });
    let mut event = Event::new(EVENT_ENTER, function.index);
    if VALUES.load(Ordering::Relaxed) {
        let mut ranges = [(0usize, 0u32); MAX_RANGES];
        let mut fresh = false;
        let layout = function.arguments.get_or_init(|| {
            let count = arguments_now(function.id, elt_info, &mut ranges)?;
            fresh = true;
            Some(
                ranges[..count]
                    .iter()
                    .map(|&(start, length)| (place(start, length, elt_info, false), length))
                    .collect(),
            )
        });
        let count = match layout {
            Some(layout) if !fresh => {
                let count = layout.len().min(MAX_RANGES);
                let verify = VERIFY.load(Ordering::Relaxed);
                let mut now = [(0usize, 0u32); MAX_RANGES];
                let asked = (verify || layout.iter().any(|&(p, _)| p == Place::Runtime))
                    .then(|| arguments_now(function.id, elt_info, &mut now))
                    .flatten();
                for (i, &(place, size)) in layout.iter().enumerate().take(count) {
                    ranges[i] = match (locate(place, elt_info), asked) {
                        (Some(start), Some(n)) if verify && i < n => {
                            if (now[i].1 != size || !same_bytes(start, now[i].0, size))
                                && !function.mismatched.swap(true, Ordering::Relaxed)
                            {
                                note(&format!(
                                    "argument {i} ({place:?}) of function {} isn't where it was",
                                    function.index
                                ));
                            }
                            (start, size)
                        }
                        (Some(start), _) => (start, size),
                        (None, Some(n)) if i < n => now[i],
                        (None, _) => (0, size),
                    };
                }
                count
            }
            Some(layout) => layout.len().min(MAX_RANGES),
            None => 0,
        };

        let plan = function.plan.as_ref().filter(|p| p.arguments.len() == count);
        if plan.is_none() {
            event.flag(FLAG_RAW);
        }

        event.put(&[count as u8]);
        for (i, &(start, size)) in ranges[..count].iter().enumerate() {
            let capture = plan.map_or(Capture::Raw, |p| p.arguments[i]);
            if !event.value(capture, start, size) {
                event.flag(FLAG_CUT);
                break;
            }
        }
    } else {
        event.put(&[0]);
    }

    let depth = state.frames.len() - 1;
    state.write(event.finish(), depth);
}

unsafe fn returned_now(function: usize, elt_info: usize) -> Option<(usize, u32)> {
    let mut value = ArgumentRange::default();
    (info().leave_value(function, elt_info, &mut value) >= 0 && value.start != 0)
        .then_some((value.start, value.length))
}

/// FunctionLeave3WithInfo: the return and its value.
pub unsafe extern "system" fn leave(client: usize, elt_info: usize) {
    let function = &*(client as *const Function);
    let state = state();
    state.frames.pop();
    let mut event = Event::new(EVENT_LEAVE, function.index);
    let returns = function.plan.as_ref().map(|p| p.returned);
    if VALUES.load(Ordering::Relaxed) && returns != Some(None) {
        let mut now = None;
        let layout = function.returned.get_or_init(|| {
            now = returned_now(function.id, elt_info);
            now.map(|(start, size)| (place(start, size, elt_info, true), size))
        });
        let value = match (now, layout) {
            (Some(value), _) => Some(value),
            (None, Some((place, size))) => match locate(*place, elt_info) {
                Some(start) if VERIFY.load(Ordering::Relaxed) => {
                    let value = returned_now(function.id, elt_info);
                    if !value.is_some_and(|(s, l)| l == *size && same_bytes(start, s, l))
                        && !function.mismatched.swap(true, Ordering::Relaxed)
                    {
                        note(&format!(
                            "the returned value ({place:?}) of function {} isn't where it was",
                            function.index
                        ));
                    }
                    Some((start, *size))
                }
                Some(start) => Some((start, *size)),
                None => returned_now(function.id, elt_info),
            },
            (None, None) => None,
        };
        match value {
            Some((start, size)) => {
                if returns.is_none() {
                    event.flag(FLAG_RAW);
                }

                event.put(&[1]);
                if !event.value(returns.flatten().unwrap_or(Capture::Raw), start, size) {
                    event.flag(FLAG_CUT);
                }
            }
            None => event.put(&[0]),
        }
    } else {
        event.put(&[0]);
    }

    let depth = state.frames.len() + 1;
    state.write(event.finish(), depth);
}

/// FunctionTailcall3WithInfo: the frame is replaced by its callee's, so it ends here.
pub unsafe extern "system" fn tailcall(client: usize, _elt_info: usize) {
    let function = &*(client as *const Function);
    let state = state();
    state.frames.pop();
    let mut event = Event::new(EVENT_TAILCALL, function.index);
    let depth = state.frames.len() + 1;
    state.write(event.finish(), depth);
}

/// ExceptionThrown: on the throwing thread, in the frame that threw (its innermost recorded frame,
/// 0 when none is).
pub fn thrown(object: usize) {
    let state = state();
    let function = state.frames.last().map_or(0, |f| f.index);
    let mut event = Event::new(EVENT_THROW, function);
    let slot = object;
    // SAFETY: the exception object is live for the callback; its reference is read from `slot`.
    unsafe {
        event.value(Capture::Reference, &slot as *const usize as usize, size_of::<usize>() as u32);
    }
    let depth = state.frames.len();
    state.write(event.finish(), depth);
}

/// ExceptionUnwindFunctionEnter: the exception's second pass reached a frame. The runtime reports
/// it for each frame the exception leaves and for the frame that catches it; only the first kind's
/// unwind leaves it (`exception_unwind_function_leave`). The leave hook isn't called for a frame
/// the exception leaves.
pub fn unwinding(function: usize) {
    state().unwinding = Some(function);
}

/// ExceptionUnwindFunctionLeave: the frame the unwind entered is gone.
pub fn unwound() {
    let state = state();
    if let Some(function) = state.unwinding.take() {
        if let Some(&frame) = state.frames.last().filter(|f| f.id == function) {
            state.frames.pop();
            let mut event = Event::new(EVENT_UNWIND, frame.index);
            let depth = state.frames.len() + 1;
            state.write(event.finish(), depth);
        }
    }
}

/// ExceptionCatcherEnter: the frame the unwind entered last catches the exception, and carries on.
pub fn caught(function: usize) {
    let state = state();
    state.unwinding = None;
    if let Some(&frame) = state.frames.last().filter(|f| f.id == function) {
        let mut event = Event::new(EVENT_CATCH, frame.index);
        let depth = state.frames.len();
        state.write(event.finish(), depth);
    }
}
