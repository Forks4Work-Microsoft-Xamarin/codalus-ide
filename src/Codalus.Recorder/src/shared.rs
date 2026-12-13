//! The recording: a file the program maps and the debug companion reads at a stop
//! (`CODALUS_RECORDER_LOG`). Every number in it is little-endian. Its layout, which
//! `Codalus.Debugging`'s `RecordingReader` reads, is:
//!
//! - **The header**, 4 KB: the magic and version, where the other parts are, the chunk
//!   allocator's counter, the process, the clock's reference points, and notes (text the recorder
//!   writes about itself: why it isn't recording, a layout that moved).
//! - **The modules**, each the length of its path and the path in UTF-8, padded to 4 bytes. A
//!   module is known by its offset in this part.
//! - **The functions**, 16 bytes each: the module's offset, the method's token, the number of
//!   arguments captured and whether the method returns a value. A function is known by its index,
//!   from 1.
//! - **The chunks**, 64 KB each. A thread writes its events into the chunk it holds; when it is
//!   full it takes the next one, and the oldest chunk of all is the next to be taken, so the oldest
//!   calls drop out first. A chunk's header says whose it is, its place in the order chunks were
//!   taken, how much of it is written, and the thread's call depth when it was taken.
//!
//! Nothing on the recording path takes a lock: a thread writes only its own chunk, and taking a
//! chunk is one atomic increment (and a compare-and-swap, to skip a chunk another thread still
//! holds). The companion reads while the debugger has the program stopped.

use std::fs::OpenOptions;
use std::sync::atomic::{AtomicU32, AtomicU64, Ordering};

pub const MAGIC: &[u8; 8] = b"CDLSREC\0";
pub const VERSION: u32 = 1;
pub const HEADER_SIZE: usize = 4096;
pub const CHUNK_SIZE: usize = 64 * 1024;
pub const CHUNK_HEADER: usize = 64;
pub const FUNCTION_SIZE: usize = 16;
const NOTES_AT: usize = 2048;

// The header's fields.
const H_VERSION: usize = 8;
const H_HEADER_SIZE: usize = 12;
const H_CHUNK_SIZE: usize = 16;
const H_CHUNK_COUNT: usize = 20;
const H_CHUNKS_AT: usize = 24;
const H_FUNCTIONS_AT: usize = 32;
const H_FUNCTION_CAPACITY: usize = 40;
const H_FUNCTION_COUNT: usize = 44;
const H_MODULES_AT: usize = 48;
const H_MODULES_CAPACITY: usize = 56;
const H_MODULES_USED: usize = 60;
const H_NEXT_CHUNK: usize = 64;
const H_PROCESS: usize = 72;
const H_POINTER_SIZE: usize = 76;
const H_START_TICKS: usize = 80;
const H_START_TIME: usize = 88;
const H_LAST_TICKS: usize = 96;
const H_LAST_TIME: usize = 104;
const H_GC_COUNT: usize = 112;
const H_NOTES_USED: usize = 120;
const H_DROPPED: usize = 124;

// A chunk's header's fields.
const C_STATE: usize = 0;
const C_USED: usize = 4;
const C_SEQUENCE: usize = 8;
const C_THREAD: usize = 16;
const C_DEPTH: usize = 24;

// A chunk never taken is 0, free.
const HELD: u32 = 1;
const FULL: u32 = 2;

pub struct Recording {
    base: *mut u8,
    chunk_count: usize,
    chunks_at: usize,
    functions_at: usize,
    function_capacity: u32,
    modules_at: usize,
    modules_capacity: u32,
}

// SAFETY: the mapping lives as long as the process, and every shared field is written through
// atomics or by the one thread that holds its chunk.
unsafe impl Send for Recording {}
unsafe impl Sync for Recording {}

impl Recording {
    /// Creates the file at `path`, `bytes` long, and maps it. None when it can't be.
    pub fn create(path: &str, bytes: usize) -> Option<Recording> {
        let bytes = bytes.clamp(1 << 20, 4 << 30);
        let function_capacity = ((bytes / 32) / FUNCTION_SIZE).clamp(4096, 1 << 20);
        let modules_capacity = (bytes / 256).clamp(64 * 1024, 4 << 20);
        let functions_at = HEADER_SIZE + modules_capacity;
        let chunks_at = align(functions_at + function_capacity * FUNCTION_SIZE, CHUNK_SIZE);
        let chunk_count = (bytes.saturating_sub(chunks_at) / CHUNK_SIZE).max(16);
        let size = chunks_at + chunk_count * CHUNK_SIZE;

        let file = OpenOptions::new().read(true).write(true).create(true).truncate(true).open(path);
        let file = file.ok()?;
        file.set_len(size as u64).ok()?;
        let base = map(&file, size)?;
        let recording = Recording {
            base,
            chunk_count,
            chunks_at,
            functions_at,
            function_capacity: function_capacity as u32,
            modules_at: HEADER_SIZE,
            modules_capacity: modules_capacity as u32,
        };
        recording.write_header();
        Some(recording)
    }

    fn write_header(&self) {
        let (ticks, time) = (crate::log::ticks(), now());
        self.put_u32(H_VERSION, VERSION);
        self.put_u32(H_HEADER_SIZE, HEADER_SIZE as u32);
        self.put_u32(H_CHUNK_SIZE, CHUNK_SIZE as u32);
        self.put_u32(H_CHUNK_COUNT, self.chunk_count as u32);
        self.put_u64(H_CHUNKS_AT, self.chunks_at as u64);
        self.put_u64(H_FUNCTIONS_AT, self.functions_at as u64);
        self.put_u32(H_FUNCTION_CAPACITY, self.function_capacity);
        self.put_u64(H_MODULES_AT, self.modules_at as u64);
        self.put_u32(H_MODULES_CAPACITY, self.modules_capacity);
        self.put_u32(H_PROCESS, std::process::id());
        self.put_u32(H_POINTER_SIZE, std::mem::size_of::<usize>() as u32);
        self.put_u64(H_START_TICKS, ticks);
        self.put_u64(H_START_TIME, time);
        self.put_u64(H_LAST_TICKS, ticks);
        self.put_u64(H_LAST_TIME, time);
        // The magic last: a reader that sees it sees the rest.
        std::sync::atomic::fence(Ordering::Release);
        // SAFETY: the header is in the mapping.
        unsafe { std::ptr::copy_nonoverlapping(MAGIC.as_ptr(), self.base, MAGIC.len()) };
    }

    fn put_u32(&self, at: usize, value: u32) {
        self.atomic_u32(at).store(value, Ordering::Relaxed);
    }

    fn put_u64(&self, at: usize, value: u64) {
        self.atomic_u64(at).store(value, Ordering::Relaxed);
    }

    fn atomic_u32(&self, at: usize) -> &AtomicU32 {
        // SAFETY: `at` is a 4-byte aligned offset inside the mapping, which outlives the program.
        unsafe { &*(self.base.add(at) as *const AtomicU32) }
    }

    fn atomic_u64(&self, at: usize) -> &AtomicU64 {
        // SAFETY: as above, 8-byte aligned.
        unsafe { &*(self.base.add(at) as *const AtomicU64) }
    }

    /// Appends a line to the notes; a note that doesn't fit is dropped.
    pub fn note(&self, text: &str) {
        let line = format!("{text}\n");
        let used = self.atomic_u32(H_NOTES_USED);
        let at = used.fetch_add(line.len() as u32, Ordering::AcqRel) as usize;
        if NOTES_AT + at + line.len() <= HEADER_SIZE {
            // SAFETY: the range was reserved above and lies in the header.
            unsafe {
                std::ptr::copy_nonoverlapping(
                    line.as_ptr(),
                    self.base.add(NOTES_AT + at),
                    line.len(),
                );
            }
        }
    }

    /// Adds a module's path; its offset, or None when the part is full.
    pub fn add_module(&self, path: &str) -> Option<u32> {
        let size = align(4 + path.len(), 4) as u32;
        let at = self.atomic_u32(H_MODULES_USED).fetch_add(size, Ordering::AcqRel);
        if at.checked_add(size)? > self.modules_capacity {
            return None;
        }

        let to = self.modules_at + at as usize;
        // SAFETY: the range was reserved above and lies in the modules' part.
        unsafe {
            std::ptr::copy_nonoverlapping(
                (path.len() as u32).to_le_bytes().as_ptr(),
                self.base.add(to),
                4,
            );
            std::ptr::copy_nonoverlapping(path.as_ptr(), self.base.add(to + 4), path.len());
        }

        Some(at)
    }

    /// Adds a function; its index (from 1), or 0 when the part is full.
    pub fn add_function(&self, module: u32, token: u32, arguments: u32, returns: bool) -> u32 {
        let count = self.atomic_u32(H_FUNCTION_COUNT);
        let index = count.fetch_add(1, Ordering::AcqRel);
        if index >= self.function_capacity {
            return 0;
        }

        let at = self.functions_at + index as usize * FUNCTION_SIZE;
        self.put_u32(at, module);
        self.put_u32(at + 4, token);
        self.put_u32(at + 8, arguments | if returns { 0x8000_0000 } else { 0 });
        index + 1
    }

    pub fn gc_started(&self) {
        self.atomic_u32(H_GC_COUNT).fetch_add(1, Ordering::Relaxed);
    }

    #[inline(always)]
    pub fn gc_count(&self) -> u32 {
        self.atomic_u32(H_GC_COUNT).load(Ordering::Relaxed)
    }

    /// Takes the next chunk for a thread: the oldest of all, skipping one another thread holds.
    /// Its address, or None when every chunk is held (an event is then dropped, and counted).
    pub fn take_chunk(&self, thread: u64, depth: u32) -> Option<*mut u8> {
        let next = self.atomic_u64(H_NEXT_CHUNK);
        for _ in 0..self.chunk_count {
            let sequence = next.fetch_add(1, Ordering::AcqRel);
            let at = self.chunks_at + (sequence as usize % self.chunk_count) * CHUNK_SIZE;
            let state = self.atomic_u32(at + C_STATE);
            let old = state.load(Ordering::Acquire);
            if old == HELD
                || state.compare_exchange(old, HELD, Ordering::AcqRel, Ordering::Acquire).is_err()
            {
                continue;
            }

            self.atomic_u32(at + C_USED).store(0, Ordering::Release);
            self.put_u64(at + C_THREAD, thread);
            self.put_u32(at + C_DEPTH, depth);
            self.atomic_u64(at + C_SEQUENCE).store(sequence + 1, Ordering::Release);
            // A clock reference now and then, for the companion to turn ticks into time.
            self.put_u64(H_LAST_TICKS, crate::log::ticks());
            self.put_u64(H_LAST_TIME, now());
            // SAFETY: the chunk is in the mapping.
            return Some(unsafe { self.base.add(at) });
        }

        self.atomic_u32(H_DROPPED).fetch_add(1, Ordering::Relaxed);
        None
    }

    /// Gives a chunk back once it is full or its thread ends.
    pub fn release_chunk(chunk: *mut u8) {
        // SAFETY: `chunk` came from `take_chunk`.
        let state = unsafe { &*(chunk.add(C_STATE) as *const AtomicU32) };
        state.store(FULL, Ordering::Release);
    }

    /// Publishes how much of a chunk is written: the companion reads up to here.
    #[inline(always)]
    pub fn set_used(chunk: *mut u8, used: u32) {
        // SAFETY: `chunk` came from `take_chunk`.
        let field = unsafe { &*(chunk.add(C_USED) as *const AtomicU32) };
        field.store(used, Ordering::Release);
    }
}

fn align(value: usize, to: usize) -> usize {
    value.div_ceil(to) * to
}

/// The time now, in 100-nanosecond units since 1970.
fn now() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |d| (d.as_nanos() / 100) as u64)
}

#[cfg(unix)]
fn map(file: &std::fs::File, size: usize) -> Option<*mut u8> {
    use std::ffi::c_void;
    use std::os::fd::AsRawFd;

    extern "C" {
        fn mmap(
            address: *mut c_void,
            length: usize,
            protection: i32,
            flags: i32,
            fd: i32,
            offset: i64,
        ) -> *mut c_void;
    }

    const PROT_READ: i32 = 1;
    const PROT_WRITE: i32 = 2;
    const MAP_SHARED: i32 = 1;
    // SAFETY: a shared mapping of a file this function opened; the mapping outlives the file's
    // handle, as mmap allows.
    let base = unsafe {
        mmap(std::ptr::null_mut(), size, PROT_READ | PROT_WRITE, MAP_SHARED, file.as_raw_fd(), 0)
    };
    (base as isize != -1 && !base.is_null()).then_some(base as *mut u8)
}

#[cfg(windows)]
fn map(file: &std::fs::File, size: usize) -> Option<*mut u8> {
    use std::ffi::c_void;
    use std::os::windows::io::AsRawHandle;

    #[link(name = "kernel32")]
    extern "system" {
        fn CreateFileMappingW(
            file: *mut c_void,
            attributes: *mut c_void,
            protection: u32,
            size_high: u32,
            size_low: u32,
            name: *const u16,
        ) -> *mut c_void;
        fn MapViewOfFile(
            mapping: *mut c_void,
            access: u32,
            offset_high: u32,
            offset_low: u32,
            bytes: usize,
        ) -> *mut c_void;
    }

    const PAGE_READWRITE: u32 = 0x04;
    const FILE_MAP_WRITE: u32 = 0x02;
    // SAFETY: a view of a file this function opened; the view keeps the mapping alive.
    unsafe {
        let mapping = CreateFileMappingW(
            file.as_raw_handle(),
            std::ptr::null_mut(),
            PAGE_READWRITE,
            (size as u64 >> 32) as u32,
            size as u32,
            std::ptr::null(),
        );
        if mapping.is_null() {
            return None;
        }

        let base = MapViewOfFile(mapping, FILE_MAP_WRITE, 0, 0, size);
        (!base.is_null()).then_some(base as *mut u8)
    }
}

/// The calling thread's id as the operating system knows it, which is the id the debugger gives the
/// thread (ICorDebugThread::GetID).
pub fn thread_id() -> u64 {
    #[cfg(windows)]
    {
        #[link(name = "kernel32")]
        extern "system" {
            fn GetCurrentThreadId() -> u32;
        }

        // SAFETY: no arguments.
        unsafe { GetCurrentThreadId() as u64 }
    }

    #[cfg(target_os = "linux")]
    {
        extern "C" {
            fn syscall(number: i64, ...) -> i64;
        }

        #[cfg(target_arch = "x86_64")]
        const SYS_GETTID: i64 = 186;
        #[cfg(target_arch = "aarch64")]
        const SYS_GETTID: i64 = 178;
        // SAFETY: gettid takes no arguments.
        unsafe { syscall(SYS_GETTID) as u64 }
    }

    #[cfg(target_os = "macos")]
    {
        extern "C" {
            fn pthread_threadid_np(thread: *mut std::ffi::c_void, id: *mut u64) -> i32;
        }

        let mut id = 0u64;
        // SAFETY: a null thread is the calling thread.
        unsafe { pthread_threadid_np(std::ptr::null_mut(), &mut id) };
        id
    }
}
