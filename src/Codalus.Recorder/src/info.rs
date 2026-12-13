//! The runtime's ICorProfilerInfo3, called through its table of methods. The slots are the methods'
//! places in dotnet/runtime's `corprof.idl` (MIT): IUnknown's three, then ICorProfilerInfo's,
//! ICorProfilerInfo2's and ICorProfilerInfo3's in their order.

use std::ffi::c_void;
use std::mem::transmute;

use crate::HResult;

#[repr(C)]
#[derive(Clone, Copy, PartialEq, Eq)]
pub struct Guid {
    data1: u32,
    data2: u16,
    data3: u16,
    data4: [u8; 8],
}

impl Guid {
    pub const fn new(data1: u32, data2: u16, data3: u16, data4: [u8; 8]) -> Self {
        Self { data1, data2, data3, data4 }
    }
}

const IID_ICORPROFILERINFO3: Guid =
    Guid::new(0xB555_ED4F, 0x452A, 0x4E54, [0x8B, 0x39, 0xB5, 0x36, 0x0B, 0xAD, 0x32, 0xA0]);

const SLOT_QUERY_INTERFACE: usize = 0;
const SLOT_GET_FUNCTION_INFO: usize = 15;
const SLOT_SET_EVENT_MASK: usize = 16;
const SLOT_GET_MODULE_INFO: usize = 20;
const SLOT_SET_FUNCTION_ID_MAPPER2: usize = 59;
const SLOT_SET_ENTER_LEAVE_FUNCTION_HOOKS3_WITH_INFO: usize = 62;
const SLOT_GET_FUNCTION_ENTER3_INFO: usize = 63;
const SLOT_GET_FUNCTION_LEAVE3_INFO: usize = 64;

/// COR_PRF_FUNCTION_ARGUMENT_RANGE: a run of an argument's bytes (or the returned value's), spilled
/// to memory.
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct ArgumentRange {
    pub start: usize,
    pub length: u32,
}

/// The most argument ranges one call's are read into: a call with more has its first ones recorded.
pub const MAX_RANGES: usize = 16;

/// COR_PRF_FUNCTION_ARGUMENT_INFO with room for <see cref="MAX_RANGES"/> ranges.
#[repr(C)]
pub struct ArgumentInfo {
    pub count: u32,
    pub total_size: u32,
    pub ranges: [ArgumentRange; MAX_RANGES],
}

pub type Hook = unsafe extern "system" fn(function: usize, elt_info: usize);
pub type Mapper =
    unsafe extern "system" fn(function: usize, client_data: *mut c_void, hook: *mut i32) -> usize;

#[derive(Clone, Copy)]
pub struct Info(pub *mut c_void);

impl Info {
    /// The runtime's ICorProfilerInfo3 from the IUnknown `Initialize` gets, or None on a runtime
    /// without it.
    ///
    /// # Safety `unknown` is the runtime's IUnknown.
    pub unsafe fn query(unknown: *mut c_void) -> Option<Info> {
        if unknown.is_null() {
            return None;
        }

        let query: unsafe extern "system" fn(
            *mut c_void,
            *const Guid,
            *mut *mut c_void,
        ) -> HResult = transmute(slot(unknown, SLOT_QUERY_INTERFACE));
        let mut info = std::ptr::null_mut();
        (query(unknown, &IID_ICORPROFILERINFO3, &mut info) >= 0 && !info.is_null())
            .then_some(Info(info))
    }

    pub unsafe fn set_event_mask(self, mask: u32) -> HResult {
        let f: unsafe extern "system" fn(*mut c_void, u32) -> HResult =
            transmute(slot(self.0, SLOT_SET_EVENT_MASK));
        f(self.0, mask)
    }

    pub unsafe fn set_function_id_mapper2(self, mapper: Mapper) -> HResult {
        let f: unsafe extern "system" fn(*mut c_void, Mapper, *mut c_void) -> HResult =
            transmute(slot(self.0, SLOT_SET_FUNCTION_ID_MAPPER2));
        f(self.0, mapper, std::ptr::null_mut())
    }

    pub unsafe fn set_enter_leave_hooks(self, enter: Hook, leave: Hook, tailcall: Hook) -> HResult {
        let f: unsafe extern "system" fn(*mut c_void, Hook, Hook, Hook) -> HResult =
            transmute(slot(self.0, SLOT_SET_ENTER_LEAVE_FUNCTION_HOOKS3_WITH_INFO));
        f(self.0, enter, leave, tailcall)
    }

    /// The function's module and metadata token.
    pub unsafe fn function_info(self, function: usize) -> Option<(usize, u32)> {
        let f: unsafe extern "system" fn(
            *mut c_void,
            usize,
            *mut usize,
            *mut usize,
            *mut u32,
        ) -> HResult = transmute(slot(self.0, SLOT_GET_FUNCTION_INFO));
        let (mut class, mut module, mut token) = (0usize, 0usize, 0u32);
        (f(self.0, function, &mut class, &mut module, &mut token) >= 0).then_some((module, token))
    }

    /// The module's file path (empty for a module loaded from memory).
    pub unsafe fn module_path(self, module: usize) -> Option<String> {
        let f: unsafe extern "system" fn(
            *mut c_void,
            usize,
            *mut *const u8,
            u32,
            *mut u32,
            *mut u16,
            *mut usize,
        ) -> HResult = transmute(slot(self.0, SLOT_GET_MODULE_INFO));
        let mut name = [0u16; 1024];
        let (mut base, mut length, mut assembly) = (std::ptr::null(), 0u32, 0usize);
        if f(
            self.0,
            module,
            &mut base,
            name.len() as u32,
            &mut length,
            name.as_mut_ptr(),
            &mut assembly,
        ) < 0
        {
            return None;
        }

        // The length counts the terminating null.
        let length = (length as usize).min(name.len());
        let end = name[..length].iter().position(|&c| c == 0).unwrap_or(length);
        Some(String::from_utf16_lossy(&name[..end]))
    }

    /// The call's arguments, where the runtime spilled them (only valid during the enter hook).
    #[inline(always)]
    pub unsafe fn enter_arguments(
        self,
        function: usize,
        elt_info: usize,
        arguments: *mut ArgumentInfo,
    ) -> HResult {
        let f: unsafe extern "system" fn(
            *mut c_void,
            usize,
            usize,
            *mut usize,
            *mut u32,
            *mut ArgumentInfo,
        ) -> HResult = transmute(slot(self.0, SLOT_GET_FUNCTION_ENTER3_INFO));
        let mut frame = 0usize;
        let mut size = std::mem::size_of::<ArgumentInfo>() as u32;
        f(self.0, function, elt_info, &mut frame, &mut size, arguments)
    }

    /// The returned value's bytes (only valid during the leave hook; empty for a method that
    /// returns nothing).
    #[inline(always)]
    pub unsafe fn leave_value(
        self,
        function: usize,
        elt_info: usize,
        value: *mut ArgumentRange,
    ) -> HResult {
        let f: unsafe extern "system" fn(
            *mut c_void,
            usize,
            usize,
            *mut usize,
            *mut ArgumentRange,
        ) -> HResult = transmute(slot(self.0, SLOT_GET_FUNCTION_LEAVE3_INFO));
        let mut frame = 0usize;
        f(self.0, function, elt_info, &mut frame, value)
    }
}

#[inline(always)]
unsafe fn slot(object: *mut c_void, index: usize) -> usize {
    *(*(object as *const *const usize)).add(index)
}
