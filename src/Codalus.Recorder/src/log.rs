//! The threads' logs and the hooks that write them. Each thread writes only its own log, through a
//! thread-local pointer: no lock is taken on the recording path. The mapper, called once a function
//! as it is compiled, and the first event of a thread take the one lock, to list what the dump
//! reads.

use std::cell::Cell;
use std::collections::HashMap;
use std::ffi::c_void;
use std::fmt::Write as _;
use std::io::Write as _;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Mutex, OnceLock};

use crate::info::{ArgumentInfo, ArgumentRange, Info, MAX_RANGES};
use crate::INFO;

const EVENT_ENTER: u8 = 1;
const EVENT_LEAVE: u8 = 2;
const EVENT_UNWIND: u8 = 3;
const EVENT_THROW: u8 = 4;
const EVENT_TAILCALL: u8 = 5;

/// An event's header: its kind, its payload's length, the function and the clock.
const HEADER: usize = 1 + 1 + 8 + 8;

/// The most bytes of a call's arguments recorded (the spike copies them raw; M67a decodes them by
/// signature).
const MAX_ARGUMENT_BYTES: usize = 64;

/// The most bytes of a returned value recorded.
const MAX_RETURN_BYTES: usize = 16;

struct Settings {
    /// The modules recorded, by file name without the extension, in lower case
    /// (`CODALUS_RECORDER_MODULES`).
    modules: Vec<String>,
    /// Each thread's log's size (`CODALUS_RECORDER_THREAD_KB`).
    thread_bytes: usize,
    /// Whether the calls' arguments and returned values are recorded (`CODALUS_RECORDER_VALUES`, 1
    /// unless 0): without them the runtime calls the hooks on a cheaper path, which the spike
    /// measures against.
    values: bool,
    /// Where `Shutdown` writes what the logs hold (`CODALUS_RECORDER_DUMP`), for the tests.
    dump: Option<String>,
}

static SETTINGS: OnceLock<Settings> = OnceLock::new();

/// The functions the mapper hooked: their module's file name and metadata token, for the dump.
static FUNCTIONS: Mutex<Option<HashMap<usize, (String, u32)>>> = Mutex::new(None);

/// Whether each module the mapper saw is recorded, and its file name.
static MODULES: Mutex<Option<HashMap<usize, Option<String>>>> = Mutex::new(None);

/// Every thread's log, for the dump. A log outlives its thread.
static LOGS: Mutex<Vec<usize>> = Mutex::new(Vec::new());

static NOTES: Mutex<Vec<String>> = Mutex::new(Vec::new());

pub fn configure() {
    let modules = std::env::var("CODALUS_RECORDER_MODULES")
        .unwrap_or_default()
        .split([';', ':'])
        .map(|m| m.trim().to_lowercase())
        .filter(|m| !m.is_empty())
        .collect();
    let thread_kb = std::env::var("CODALUS_RECORDER_THREAD_KB")
        .ok()
        .and_then(|v| v.parse::<usize>().ok())
        .unwrap_or(4096);
    let dump = std::env::var("CODALUS_RECORDER_DUMP").ok().filter(|v| !v.is_empty());
    let values = std::env::var("CODALUS_RECORDER_VALUES").map_or(true, |v| v.trim() != "0");
    VALUES.store(values, Ordering::Relaxed);
    VERIFY.store(
        std::env::var("CODALUS_RECORDER_VERIFY").is_ok_and(|v| v.trim() == "1"),
        Ordering::Relaxed,
    );
    let _ = SETTINGS.set(Settings {
        modules,
        thread_bytes: thread_kb.clamp(64, 1 << 20) * 1024,
        values,
        dump,
    });
}

static VALUES: AtomicBool = AtomicBool::new(true);

/// Whether each call's layout is read through the runtime as well and compared with the first
/// call's (`CODALUS_RECORDER_VERIFY=1`): the tests' proof that the cached layouts hold on each
/// platform.
static VERIFY: AtomicBool = AtomicBool::new(false);

pub fn values() -> bool {
    SETTINGS.get().is_none_or(|s| s.values)
}

pub fn note(text: &str) {
    if let Ok(mut notes) = NOTES.lock() {
        notes.push(text.to_owned());
    }
}

struct ThreadLog {
    index: usize,
    buffer: Box<[u8]>,
    position: usize,
    wraps: u64,
    /// The hooked frames on this thread, innermost last: an unwinding frame is popped only if it is
    /// one of them.
    frames: Vec<usize>,
    /// The frame the exception's unwind entered last, popped when the unwind leaves it.
    unwinding: Option<usize>,
    enters: u64,
    leaves: u64,
    unwinds: u64,
    throws: u64,
}

impl ThreadLog {
    #[inline(always)]
    fn write(&mut self, kind: u8, function: usize, payload: &[u8]) {
        let size = HEADER + payload.len();
        if self.position + size > self.buffer.len() {
            // A zero kind ends the written part before the wrap.
            if self.position < self.buffer.len() {
                self.buffer[self.position] = 0;
            }

            self.position = 0;
            self.wraps += 1;
        }

        let at = &mut self.buffer[self.position..self.position + size];
        at[0] = kind;
        at[1] = payload.len() as u8;
        at[2..10].copy_from_slice(&(function as u64).to_le_bytes());
        at[10..18].copy_from_slice(&ticks().to_le_bytes());
        at[18..].copy_from_slice(payload);
        self.position += size;
    }
}

thread_local! {
    static LOG: Cell<*mut ThreadLog> = const { Cell::new(std::ptr::null_mut()) };
}

#[inline(always)]
fn log() -> &'static mut ThreadLog {
    let log = LOG.with(Cell::get);
    if !log.is_null() {
        // SAFETY: only this thread writes its log, and the log is never freed.
        return unsafe { &mut *log };
    }

    new_log()
}

#[cold]
fn new_log() -> &'static mut ThreadLog {
    let bytes = SETTINGS.get().map_or(4 << 20, |s| s.thread_bytes);
    let mut logs = LOGS.lock().unwrap_or_else(|e| e.into_inner());
    let log = Box::leak(Box::new(ThreadLog {
        index: logs.len(),
        buffer: vec![0u8; bytes].into_boxed_slice(),
        position: 0,
        wraps: 0,
        frames: Vec::with_capacity(256),
        unwinding: None,
        enters: 0,
        leaves: 0,
        unwinds: 0,
        throws: 0,
    }));
    logs.push(log as *mut ThreadLog as usize);
    LOG.with(|cell| cell.set(log));
    log
}

/// A clock that costs a few cycles to read: the time stamp counter on x64, the virtual counter on
/// arm64.
#[inline(always)]
fn ticks() -> u64 {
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
    /// Where the arguments are, relative to the hook's `COR_PRF_ELT_INFO`, learned at the first
    /// call: the runtime works them out from the signature on every `GetFunctionEnter3Info`, which
    /// costs more than the rest of the call. None: read through the runtime every call.
    arguments: OnceLock<Option<Vec<(Place, u32)>>>,
    /// Where the returned value is, the same way.
    returned: OnceLock<Option<(Place, u32)>>,
    /// Whether the verify mode found a call whose layout differed from the first one's (it notes it
    /// once).
    mismatched: AtomicBool,
}

/// Where a range is, relative to the hook's `COR_PRF_ELT_INFO`.
#[derive(Clone, Copy)]
enum Place {
    /// At this offset: a register the runtime's hook stub spilled, or a stack argument above it.
    At(isize),
    /// At the address held at this offset: a struct the caller copied and passes by reference
    /// (Windows x64 for every struct but those of 1, 2, 4 or 8 bytes, arm64 for those over 16), or
    /// a value returned through a buffer the caller gave. Its address is the caller's copy, so it
    /// moves with the caller (run 49052841124, Windows x64), but the slot that holds it doesn't.
    Through(isize),
}

impl Place {
    #[inline(always)]
    unsafe fn address(self, elt_info: usize) -> usize {
        match self {
            Place::At(offset) => elt_info.wrapping_add_signed(offset),
            Place::Through(offset) => *(elt_info.wrapping_add_signed(offset) as *const usize),
        }
    }
}

/// How far from the `COR_PRF_ELT_INFO` a range may be and still be taken for one at the same place
/// every call: the registers the runtime's hook stub spills and the stack arguments right above it.
/// A range farther away is read through the runtime every call.
const LAYOUT_WINDOW: isize = 1024;

/// How far above the `COR_PRF_ELT_INFO` the slot holding a by-reference range's address is looked
/// for: the stub's spilled registers and the caller's argument slots.
const POINTER_WINDOW: usize = 512;

/// FunctionIDMapper2: whether a function's calls are hooked, decided once as it is compiled, by its
/// module. A hooked function's client ID is its `Function`.
pub unsafe extern "system" fn map_function(
    function: usize,
    _client_data: *mut c_void,
    hook: *mut i32,
) -> usize {
    *hook = 0;
    let Some(settings) = SETTINGS.get() else {
        return function;
    };

    let Some((module, token)) = info().function_info(function) else {
        return function;
    };

    let name = {
        let mut modules = MODULES.lock().unwrap_or_else(|e| e.into_inner());
        let modules = modules.get_or_insert_with(HashMap::new);
        modules
            .entry(module)
            .or_insert_with(|| {
                let path = info().module_path(module)?;
                let file = path.rsplit(['/', '\\']).next().unwrap_or(&path).to_owned();
                let stem =
                    file.rsplit_once('.').map_or(file.as_str(), |(stem, _)| stem).to_lowercase();
                settings.modules.contains(&stem).then_some(file)
            })
            .clone()
    };

    let Some(name) = name else {
        return function;
    };

    *hook = 1;
    FUNCTIONS
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .get_or_insert_with(HashMap::new)
        .insert(function, (name, token));
    let record = Box::leak(Box::new(Function {
        id: function,
        arguments: OnceLock::new(),
        returned: OnceLock::new(),
        mismatched: AtomicBool::new(false),
    }));
    record as *mut Function as usize
}

/// Where a range the runtime reported is, for the calls after this one. A range longer than a
/// register may be passed by reference: the slot holding its address is found first.
unsafe fn place(start: usize, length: u32, elt_info: usize) -> Option<Place> {
    if length as usize > std::mem::size_of::<usize>() {
        let size = std::mem::size_of::<usize>();
        for offset in (0..POINTER_WINDOW).step_by(size) {
            if *((elt_info + offset) as *const usize) == start {
                return Some(Place::Through(offset as isize));
            }
        }
    }

    let offset = (start as isize).wrapping_sub(elt_info as isize);
    (-LAYOUT_WINDOW..LAYOUT_WINDOW).contains(&offset).then_some(Place::At(offset))
}

/// A function's module and token, for a note.
fn describe(function: usize) -> String {
    let functions = FUNCTIONS.lock().unwrap_or_else(|e| e.into_inner());
    match functions.as_ref().and_then(|f| f.get(&function)) {
        Some((module, token)) => format!("{module} {token:#010x}"),
        None => format!("{function:#x}"),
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

/// FunctionEnter3WithInfo: the call and its arguments' bytes.
pub unsafe extern "system" fn enter(client: usize, elt_info: usize) {
    let function = &*(client as *const Function);
    let log = log();
    log.enters += 1;
    log.frames.push(function.id);
    let mut payload = [0u8; MAX_ARGUMENT_BYTES];
    let mut length = 0;
    if VALUES.load(Ordering::Relaxed) {
        let mut ranges = [(0usize, 0u32); MAX_RANGES];
        let mut count = 0;
        let layout = function.arguments.get_or_init(|| {
            let count = arguments_now(function.id, elt_info, &mut ranges)?;
            ranges[..count]
                .iter()
                .map(|&(start, length)| place(start, length, elt_info).map(|p| (p, length)))
                .collect()
        });
        match layout {
            Some(layout) if !VERIFY.load(Ordering::Relaxed) => {
                for (i, &(place, size)) in layout.iter().enumerate().take(MAX_RANGES) {
                    ranges[i] = (place.address(elt_info), size);
                }
                count = layout.len().min(MAX_RANGES);
            }
            Some(layout) => {
                if let Some(now) = arguments_now(function.id, elt_info, &mut ranges) {
                    count = now;
                    let same = now == layout.len()
                        && layout.iter().zip(&ranges).all(|(&(place, l), &(start, length))| {
                            place.address(elt_info) == start && l == length
                        });
                    if !same && !function.mismatched.swap(true, Ordering::Relaxed) {
                        note(&format!("arguments moved {}", describe(function.id)));
                    }
                }
            }
            None => count = arguments_now(function.id, elt_info, &mut ranges).unwrap_or(0),
        }

        for &(start, size) in &ranges[..count] {
            let take = (size as usize).min(MAX_ARGUMENT_BYTES - length);
            std::ptr::copy_nonoverlapping(
                start as *const u8,
                payload.as_mut_ptr().add(length),
                take,
            );
            length += take;
            if length == MAX_ARGUMENT_BYTES {
                break;
            }
        }
    }

    log.write(EVENT_ENTER, function.id, &payload[..length]);
}

unsafe fn returned_now(function: usize, elt_info: usize) -> Option<(usize, u32)> {
    let mut value = ArgumentRange::default();
    (info().leave_value(function, elt_info, &mut value) >= 0 && value.start != 0)
        .then_some((value.start, value.length))
}

/// FunctionLeave3WithInfo: the return and its value's bytes.
pub unsafe extern "system" fn leave(client: usize, elt_info: usize) {
    let function = &*(client as *const Function);
    let log = log();
    log.leaves += 1;
    log.frames.pop();
    let mut payload = [0u8; MAX_RETURN_BYTES];
    let mut length = 0;
    if VALUES.load(Ordering::Relaxed) {
        let mut now = None;
        let layout = function.returned.get_or_init(|| {
            now = returned_now(function.id, elt_info);
            now.and_then(|(start, size)| place(start, size, elt_info).map(|p| (p, size)))
        });
        let value = match layout {
            Some((place, size)) if !VERIFY.load(Ordering::Relaxed) => {
                Some((place.address(elt_info), *size))
            }
            Some((place, size)) => {
                let value = returned_now(function.id, elt_info);
                if value != Some((place.address(elt_info), *size))
                    && !function.mismatched.swap(true, Ordering::Relaxed)
                {
                    note(&format!("returned value moved {}", describe(function.id)));
                }
                value
            }
            None => now.or_else(|| returned_now(function.id, elt_info)),
        };
        if let Some((start, size)) = value {
            length = (size as usize).min(MAX_RETURN_BYTES);
            std::ptr::copy_nonoverlapping(start as *const u8, payload.as_mut_ptr(), length);
        }
    }

    log.write(EVENT_LEAVE, function.id, &payload[..length]);
}

/// FunctionTailcall3WithInfo: the frame is replaced by its callee's, so it ends here.
pub unsafe extern "system" fn tailcall(client: usize, _elt_info: usize) {
    let function = &*(client as *const Function);
    let log = log();
    log.leaves += 1;
    log.frames.pop();
    log.write(EVENT_TAILCALL, function.id, &[]);
}

/// ExceptionThrown: on the throwing thread, in the frame that threw.
pub fn thrown(object: usize) {
    let log = log();
    log.throws += 1;
    let function = log.frames.last().copied().unwrap_or(0);
    log.write(EVENT_THROW, function, &(object as u64).to_le_bytes());
}

/// ExceptionUnwindFunctionEnter: the exception's second pass reached a frame. The runtime reports
/// it for each frame the exception leaves and for the frame that catches it; only the first kind's
/// unwind leaves it (`exception_unwind_function_leave`). The leave hook isn't called for a frame
/// the exception leaves.
pub fn unwinding(function: usize) {
    log().unwinding = Some(function);
}

/// ExceptionUnwindFunctionLeave: the frame the unwind entered is gone.
pub fn unwound() {
    let log = log();
    if let Some(function) = log.unwinding.take() {
        if log.frames.last() == Some(&function) {
            log.frames.pop();
            log.unwinds += 1;
            log.write(EVENT_UNWIND, function, &[]);
        }
    }
}

/// ExceptionCatcherEnter: the frame the unwind entered last catches the exception, and carries on.
pub fn caught() {
    log().unwinding = None;
}

#[derive(Default)]
struct Calls {
    enters: u64,
    leaves: u64,
    unwinds: u64,
    tailcalls: u64,
    throws: u64,
    arguments: Option<Vec<u8>>,
    returned: Option<Vec<u8>>,
}

/// Writes what the logs hold to `CODALUS_RECORDER_DUMP`, at the runtime's shutdown: each thread's
/// counts, and each recorded function's calls, with the first call's argument bytes and the first
/// return's value bytes. A log that wrapped gives its counts only.
pub fn dump() {
    let Some(path) = SETTINGS.get().and_then(|s| s.dump.clone()) else {
        return;
    };

    let mut text = String::from("recorder 1\n");
    for note in NOTES.lock().unwrap_or_else(|e| e.into_inner()).iter() {
        let _ = writeln!(text, "note {note}");
    }

    let functions = FUNCTIONS.lock().unwrap_or_else(|e| e.into_inner()).clone().unwrap_or_default();
    let mut calls: HashMap<usize, Calls> = HashMap::new();
    for &address in LOGS.lock().unwrap_or_else(|e| e.into_inner()).iter() {
        // SAFETY: the runtime is shutting down; the logs are never freed.
        let log = unsafe { &*(address as *const ThreadLog) };
        let _ = writeln!(
            text,
            "thread {} enters {} leaves {} unwinds {} throws {} wraps {}",
            log.index, log.enters, log.leaves, log.unwinds, log.throws, log.wraps
        );
        if log.wraps == 0 {
            decode(&log.buffer[..log.position], &mut calls);
        }
    }

    let mut rows: Vec<_> = calls.into_iter().collect();
    rows.sort_by_key(|(function, _)| functions.get(function).cloned());
    for (function, c) in rows {
        let (module, token) =
            functions.get(&function).cloned().unwrap_or_else(|| (String::from("?"), 0));
        let _ = writeln!(
            text,
            concat!(
                "function {} {:#010x} enters {} leaves {} unwinds {} tailcalls {} ",
                "throws {} arguments {} returned {}"
            ),
            module,
            token,
            c.enters,
            c.leaves,
            c.unwinds,
            c.tailcalls,
            c.throws,
            hex(c.arguments.as_deref()),
            hex(c.returned.as_deref())
        );
    }

    if let Ok(mut file) = std::fs::File::create(&path) {
        let _ = file.write_all(text.as_bytes());
    }
}

fn decode(mut bytes: &[u8], calls: &mut HashMap<usize, Calls>) {
    while bytes.len() >= HEADER && bytes[0] != 0 {
        let kind = bytes[0];
        let length = bytes[1] as usize;
        let function = u64::from_le_bytes(bytes[2..10].try_into().unwrap()) as usize;
        let payload = &bytes[HEADER..HEADER + length];
        bytes = &bytes[HEADER + length..];
        // A throw outside every recorded frame belongs to no recorded function.
        if function == 0 {
            continue;
        }

        let entry = calls.entry(function).or_default();
        match kind {
            EVENT_ENTER => {
                entry.enters += 1;
                entry.arguments.get_or_insert_with(|| payload.to_vec());
            }
            EVENT_LEAVE => {
                entry.leaves += 1;
                entry.returned.get_or_insert_with(|| payload.to_vec());
            }
            EVENT_UNWIND => entry.unwinds += 1,
            EVENT_TAILCALL => entry.tailcalls += 1,
            EVENT_THROW => entry.throws += 1,
            _ => {}
        }
    }
}

fn hex(bytes: Option<&[u8]>) -> String {
    match bytes {
        None => String::from("-"),
        Some([]) => String::from("none"),
        Some(bytes) => bytes.iter().map(|b| format!("{b:02x}")).collect(),
    }
}
