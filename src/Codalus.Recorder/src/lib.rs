//! The call recorder (M67, D59): CoreCLR loads this library into a program the Codalus debugger
//! launches, as the program's profiler (`CORECLR_PROFILER`, `CORECLR_PROFILER_PATH`), asks its
//! `DllGetClassObject` for a class factory, and calls the profiler's `Initialize` before any
//! managed code runs. The recorder asks for the runtime's enter and leave hooks with their
//! arguments and returned values (`SetEnterLeaveFunctionHooks3WithInfo`), keeps them to the modules
//! it is told are the user's (`SetFunctionIDMapper2`), and writes each call into its thread's log,
//! with no lock on the way.
//!
//! The log is a file the program maps (`CODALUS_RECORDER_LOG`), which the debug companion reads at
//! a stop (`shared.rs`); what is captured of each value comes from the method's signature
//! (`sig.rs`), and the companion decodes it by the same signature.
//!
//! The COM objects are plain tables of function pointers, as in `Codalus.Debugging.Device`'s
//! `ProfilerEntry`; the interfaces' layouts are dotnet/runtime's `corprof.idl` (MIT).

mod info;
mod log;
mod shared;
mod sig;

use std::ffi::c_void;
use std::sync::atomic::{AtomicPtr, AtomicUsize, Ordering};

use info::{Guid, Info};

pub type HResult = i32;
pub const S_OK: HResult = 0;
const S_FALSE: HResult = 1;
const E_NOINTERFACE: HResult = 0x8000_4002_u32 as i32;
const E_FAIL: HResult = 0x8000_4005_u32 as i32;
const CLASS_E_CLASSNOTAVAILABLE: HResult = 0x8004_0111_u32 as i32;

/// The class the runtime asks for (`CORECLR_PROFILER`): `{C0DA1005-0067-4E0C-8D5A-5EC0DED0CA11}`.
const CLSID_RECORDER: Guid =
    Guid::new(0xC0DA_1005, 0x0067, 0x4E0C, [0x8D, 0x5A, 0x5E, 0xC0, 0xDE, 0xD0, 0xCA, 0x11]);
const IID_IUNKNOWN: Guid = Guid::new(0x0000_0000, 0x0000, 0x0000, [0xC0, 0, 0, 0, 0, 0, 0, 0x46]);
const IID_ICORPROFILERCALLBACK: Guid =
    Guid::new(0x176F_BED1, 0xA55C, 0x4796, [0x98, 0xCA, 0xA9, 0xDA, 0x0E, 0xF8, 0x83, 0xE7]);
const IID_ICORPROFILERCALLBACK2: Guid =
    Guid::new(0x8A8C_C829, 0xCCF2, 0x49FE, [0xBB, 0xAE, 0x0F, 0x02, 0x22, 0x28, 0x07, 0x1A]);

/// ICorProfilerCallback's and ICorProfilerCallback2's methods, the only interfaces the recorder
/// answers for.
const CALLBACK_SLOTS: usize = 80;
const SLOT_INITIALIZE: usize = 3;
const SLOT_EXCEPTION_THROWN: usize = 54;
const SLOT_EXCEPTION_UNWIND_FUNCTION_ENTER: usize = 62;
const SLOT_EXCEPTION_UNWIND_FUNCTION_LEAVE: usize = 63;
const SLOT_EXCEPTION_CATCHER_ENTER: usize = 66;
const SLOT_GARBAGE_COLLECTION_STARTED: usize = 73;

// COR_PRF_MONITOR flags (corprof.idl).
const COR_PRF_MONITOR_EXCEPTIONS: u32 = 0x0000_0040;
const COR_PRF_MONITOR_ENTERLEAVE: u32 = 0x0000_1000;
const COR_PRF_ENABLE_FUNCTION_ARGS: u32 = 0x0200_0000;
const COR_PRF_ENABLE_FUNCTION_RETVAL: u32 = 0x0400_0000;
const COR_PRF_ENABLE_FRAME_INFO: u32 = 0x0800_0000;
/// GarbageCollectionStarted and Finished alone, which leaves the GC as it is (COR_PRF_MONITOR_GC
/// would turn concurrent collections off).
const COR_PRF_HIGH_BASIC_GC: u32 = 0x0000_0010;

/// The variables that load a profiler: the recorder clears them once loaded, so the program's own
/// children run unrecorded.
const PROFILER_VARIABLES: [&str; 6] = [
    "CORECLR_ENABLE_PROFILING",
    "CORECLR_PROFILER",
    "CORECLR_PROFILER_PATH",
    "DOTNET_ENABLE_PROFILING",
    "DOTNET_PROFILER",
    "DOTNET_PROFILER_PATH",
];

/// A COM object: its first field points at its table of methods. The objects live as long as the
/// process.
#[repr(C)]
struct ComObject {
    vtable: *const usize,
}

static FACTORY: AtomicUsize = AtomicUsize::new(0);
static PROFILER: AtomicUsize = AtomicUsize::new(0);

/// The runtime's ICorProfilerInfo3, from `Initialize` on.
pub(crate) static INFO: AtomicPtr<c_void> = AtomicPtr::new(std::ptr::null_mut());

fn new_object(vtable: Vec<usize>) -> usize {
    let vtable = Box::leak(vtable.into_boxed_slice());
    Box::leak(Box::new(ComObject { vtable: vtable.as_ptr() })) as *mut ComObject as usize
}

/// # Safety
/// Called by the runtime's loader with valid pointers.
#[no_mangle]
pub unsafe extern "system" fn DllGetClassObject(
    class_id: *const Guid,
    _interface_id: *const Guid,
    result: *mut *mut c_void,
) -> HResult {
    if result.is_null() {
        return E_FAIL;
    }

    if class_id.is_null() || *class_id != CLSID_RECORDER {
        *result = std::ptr::null_mut();
        return CLASS_E_CLASSNOTAVAILABLE;
    }

    if FACTORY.load(Ordering::Acquire) == 0 {
        let factory = new_object(vec![
            factory_query_interface as *const () as usize,
            add_ref as *const () as usize,
            release as *const () as usize,
            create_instance as *const () as usize,
            lock_server as *const () as usize,
        ]);
        let _ = FACTORY.compare_exchange(0, factory, Ordering::AcqRel, Ordering::Acquire);
    }

    *result = FACTORY.load(Ordering::Acquire) as *mut c_void;
    S_OK
}

/// The library is never unloaded while the program runs.
#[no_mangle]
pub extern "system" fn DllCanUnloadNow() -> HResult {
    S_FALSE
}

unsafe extern "system" fn factory_query_interface(
    this: *mut c_void,
    _interface_id: *const Guid,
    result: *mut *mut c_void,
) -> HResult {
    *result = this;
    S_OK
}

extern "system" fn add_ref(_this: *mut c_void) -> u32 {
    1
}

extern "system" fn release(_this: *mut c_void) -> u32 {
    1
}

extern "system" fn lock_server(_this: *mut c_void, _lock: i32) -> HResult {
    S_OK
}

unsafe extern "system" fn create_instance(
    _this: *mut c_void,
    _outer: *mut c_void,
    _interface_id: *const Guid,
    result: *mut *mut c_void,
) -> HResult {
    if PROFILER.load(Ordering::Acquire) == 0 {
        let mut vtable = vec![ignored as *const () as usize; CALLBACK_SLOTS];
        vtable[0] = profiler_query_interface as *const () as usize;
        vtable[1] = add_ref as *const () as usize;
        vtable[2] = release as *const () as usize;
        vtable[SLOT_INITIALIZE] = initialize as *const () as usize;
        vtable[SLOT_EXCEPTION_THROWN] = exception_thrown as *const () as usize;
        vtable[SLOT_EXCEPTION_UNWIND_FUNCTION_ENTER] =
            exception_unwind_function_enter as *const () as usize;
        vtable[SLOT_EXCEPTION_UNWIND_FUNCTION_LEAVE] =
            exception_unwind_function_leave as *const () as usize;
        vtable[SLOT_EXCEPTION_CATCHER_ENTER] = exception_catcher_enter as *const () as usize;
        vtable[SLOT_GARBAGE_COLLECTION_STARTED] = garbage_collection_started as *const () as usize;
        let _ =
            PROFILER.compare_exchange(0, new_object(vtable), Ordering::AcqRel, Ordering::Acquire);
    }

    *result = PROFILER.load(Ordering::Acquire) as *mut c_void;
    S_OK
}

unsafe extern "system" fn profiler_query_interface(
    this: *mut c_void,
    interface_id: *const Guid,
    result: *mut *mut c_void,
) -> HResult {
    let id = *interface_id;
    if id == IID_IUNKNOWN || id == IID_ICORPROFILERCALLBACK || id == IID_ICORPROFILERCALLBACK2 {
        *result = this;
        return S_OK;
    }

    *result = std::ptr::null_mut();
    E_NOINTERFACE
}

/// Every callback the event mask doesn't ask for. On the 64-bit platforms the recorder is built
/// for, the caller cleans the stack, so one function serves every slot whatever its arguments.
extern "system" fn ignored(_this: *mut c_void) -> HResult {
    S_OK
}

/// ICorProfilerCallback::Initialize, on the runtime's starting thread, before any managed code.
/// Whatever fails here, the program runs: unrecorded, rather than not at all.
unsafe extern "system" fn initialize(_this: *mut c_void, info_unknown: *mut c_void) -> HResult {
    // The program's children run unrecorded: the variables that loaded the recorder go, from the C
    // library's environment (native code's) and from the runtime's own copy (managed code's).
    for variable in PROFILER_VARIABLES {
        std::env::remove_var(variable);
    }

    let Some(info) = Info::query(info_unknown) else {
        return S_OK;
    };

    for variable in PROFILER_VARIABLES {
        info.remove_environment_variable(variable);
    }

    INFO.store(info.0, Ordering::Release);
    if !log::configure(info) {
        // Nowhere to record to.
        return S_OK;
    }

    // The hooks with information need one of the three flags at least
    // (CORPROF_E_INCONSISTENT_WITH_FLAGS otherwise).
    let values = if log::values() {
        COR_PRF_ENABLE_FUNCTION_ARGS | COR_PRF_ENABLE_FUNCTION_RETVAL | COR_PRF_ENABLE_FRAME_INFO
    } else {
        COR_PRF_ENABLE_FRAME_INFO
    };
    let mask = COR_PRF_MONITOR_ENTERLEAVE | COR_PRF_MONITOR_EXCEPTIONS | values;
    let hr = info.set_event_masks(mask, COR_PRF_HIGH_BASIC_GC);
    if hr < 0 {
        log::note(&format!("SetEventMask failed ({hr:#x}): not recording"));
        return S_OK;
    }

    let hr = info.set_function_id_mapper2(log::map_function);
    if hr < 0 {
        log::note(&format!("SetFunctionIDMapper2 failed ({hr:#x}): not recording"));
        let _ = info.set_event_mask(0);
        return S_OK;
    }

    let hr = info.set_enter_leave_hooks(log::enter, log::leave, log::tailcall);
    if hr < 0 {
        log::note(&format!("SetEnterLeaveFunctionHooks3WithInfo failed ({hr:#x}): not recording"));
        let _ = info.set_event_mask(0);
    }

    S_OK
}

extern "system" fn garbage_collection_started(
    _this: *mut c_void,
    _generations: i32,
    _collected: *const i32,
    _reason: i32,
) -> HResult {
    log::gc_started();
    S_OK
}

extern "system" fn exception_thrown(_this: *mut c_void, object: usize) -> HResult {
    log::thrown(object);
    S_OK
}

extern "system" fn exception_unwind_function_enter(_this: *mut c_void, function: usize) -> HResult {
    log::unwinding(function);
    S_OK
}

/// The frame the unwind entered is gone. The frame that catches gets an enter but no leave: it
/// carries on.
extern "system" fn exception_unwind_function_leave(_this: *mut c_void) -> HResult {
    log::unwound();
    S_OK
}

extern "system" fn exception_catcher_enter(
    _this: *mut c_void,
    function: usize,
    _object: usize,
) -> HResult {
    log::caught(function);
    S_OK
}
