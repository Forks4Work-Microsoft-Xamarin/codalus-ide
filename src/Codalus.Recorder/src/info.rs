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
const IID_ICORPROFILERINFO5: Guid =
    Guid::new(0x0760_2928, 0xCE38, 0x4B83, [0x81, 0xE7, 0x74, 0xAD, 0xAF, 0x78, 0x12, 0x14]);
/// ICorProfilerInfo11 (.NET 5 and later).
const IID_ICORPROFILERINFO11: Guid =
    Guid::new(0x0639_8876, 0x8987, 0x4154, [0xB6, 0x21, 0x40, 0xA0, 0x0D, 0x6E, 0x4D, 0x04]);
/// IMetaDataImport (dotnet/runtime's `cor.h`, MIT).
const IID_IMETADATAIMPORT: Guid =
    Guid::new(0x7DAC_8207, 0xD3AE, 0x4C75, [0x9B, 0x67, 0x92, 0x80, 0x1A, 0x49, 0x7D, 0x44]);

const SLOT_QUERY_INTERFACE: usize = 0;
const SLOT_RELEASE: usize = 2;
const SLOT_GET_TOKEN_AND_METADATA_FROM_FUNCTION: usize = 19;
const SLOT_GET_FUNCTION_INFO: usize = 15;
const SLOT_SET_EVENT_MASK: usize = 16;
const SLOT_GET_MODULE_INFO: usize = 20;
const SLOT_SET_FUNCTION_ID_MAPPER2: usize = 59;
const SLOT_SET_ENTER_LEAVE_FUNCTION_HOOKS3_WITH_INFO: usize = 62;
const SLOT_GET_FUNCTION_ENTER3_INFO: usize = 63;
const SLOT_GET_FUNCTION_LEAVE3_INFO: usize = 64;
const SLOT_GET_STRING_LAYOUT2: usize = 60;
const SLOT_SET_EVENT_MASK2: usize = 82;
const SLOT_SET_ENVIRONMENT_VARIABLE: usize = 100;

// IMetaDataImport's slots (`cor.h`).
const SLOT_GET_TYPE_DEF_PROPS: usize = 12;
const SLOT_GET_TYPE_REF_PROPS: usize = 14;
const SLOT_GET_METHOD_PROPS: usize = 30;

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

    /// Sets both event masks through ICorProfilerInfo5, or the first alone where the runtime has no
    /// ICorProfilerInfo5 (and so nothing the second asks for).
    pub unsafe fn set_event_masks(self, mask: u32, high: u32) -> HResult {
        let query: unsafe extern "system" fn(
            *mut c_void,
            *const Guid,
            *mut *mut c_void,
        ) -> HResult = transmute(slot(self.0, SLOT_QUERY_INTERFACE));
        let mut info5 = std::ptr::null_mut();
        if query(self.0, &IID_ICORPROFILERINFO5, &mut info5) < 0 || info5.is_null() {
            return self.set_event_mask(mask);
        }

        let f: unsafe extern "system" fn(*mut c_void, u32, u32) -> HResult =
            transmute(slot(info5, SLOT_SET_EVENT_MASK2));
        let hr = f(info5, mask, high);
        release(info5);
        hr
    }

    /// Removes an environment variable from the runtime's own copy of the environment, the one
    /// managed code reads and starts its children with (the C library's copy isn't it on Linux and
    /// macOS). False before .NET 5, which has no ICorProfilerInfo11.
    pub unsafe fn remove_environment_variable(self, name: &str) -> bool {
        let query: unsafe extern "system" fn(
            *mut c_void,
            *const Guid,
            *mut *mut c_void,
        ) -> HResult = transmute(slot(self.0, SLOT_QUERY_INTERFACE));
        let mut info11 = std::ptr::null_mut();
        if query(self.0, &IID_ICORPROFILERINFO11, &mut info11) < 0 || info11.is_null() {
            return false;
        }

        let name: Vec<u16> = name.encode_utf16().chain([0]).collect();
        let f: unsafe extern "system" fn(*mut c_void, *const u16, *const u16) -> HResult =
            transmute(slot(info11, SLOT_SET_ENVIRONMENT_VARIABLE));
        let hr = f(info11, name.as_ptr(), std::ptr::null());
        release(info11);
        hr >= 0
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

    /// Where a string's length and first character are, from the start of the object.
    pub unsafe fn string_layout(self) -> Option<(u32, u32)> {
        let f: unsafe extern "system" fn(*mut c_void, *mut u32, *mut u32) -> HResult =
            transmute(slot(self.0, SLOT_GET_STRING_LAYOUT2));
        let (mut length, mut buffer) = (0u32, 0u32);
        (f(self.0, &mut length, &mut buffer) >= 0).then_some((length, buffer))
    }

    /// The function's metadata, with its token, for reading its signature.
    pub unsafe fn metadata(self, function: usize) -> Option<(Metadata, u32)> {
        let f: unsafe extern "system" fn(
            *mut c_void,
            usize,
            *const Guid,
            *mut *mut c_void,
            *mut u32,
        ) -> HResult = transmute(slot(self.0, SLOT_GET_TOKEN_AND_METADATA_FROM_FUNCTION));
        let (mut import, mut token) = (std::ptr::null_mut(), 0u32);
        (f(self.0, function, &IID_IMETADATAIMPORT, &mut import, &mut token) >= 0
            && !import.is_null())
        .then_some((Metadata(import), token))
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

/// A module's IMetaDataImport, released when dropped.
pub struct Metadata(*mut c_void);

impl Metadata {
    /// The method's declaring type and signature blob (which lives as long as the module).
    pub unsafe fn method(&self, token: u32) -> Option<(u32, &'static [u8])> {
        let f: unsafe extern "system" fn(
            *mut c_void,
            u32,
            *mut u32,
            *mut u16,
            u32,
            *mut u32,
            *mut u32,
            *mut *const u8,
            *mut u32,
            *mut u32,
            *mut u32,
        ) -> HResult = transmute(slot(self.0, SLOT_GET_METHOD_PROPS));
        let (mut class, mut length, mut attributes) = (0u32, 0u32, 0u32);
        let (mut signature, mut size, mut rva, mut flags) = (std::ptr::null(), 0u32, 0u32, 0u32);
        let hr = f(
            self.0,
            token,
            &mut class,
            std::ptr::null_mut(),
            0,
            &mut length,
            &mut attributes,
            &mut signature,
            &mut size,
            &mut rva,
            &mut flags,
        );
        (hr >= 0 && !signature.is_null())
            .then(|| (class, std::slice::from_raw_parts(signature, size as usize)))
    }

    /// Whether the type is a struct or an enum: it extends `System.ValueType` or `System.Enum`.
    pub unsafe fn is_value_type(&self, type_def: u32) -> bool {
        let f: unsafe extern "system" fn(
            *mut c_void,
            u32,
            *mut u16,
            u32,
            *mut u32,
            *mut u32,
            *mut u32,
        ) -> HResult = transmute(slot(self.0, SLOT_GET_TYPE_DEF_PROPS));
        let (mut length, mut flags, mut extends) = (0u32, 0u32, 0u32);
        if f(self.0, type_def, std::ptr::null_mut(), 0, &mut length, &mut flags, &mut extends) < 0 {
            return false;
        }

        let name = match extends >> 24 {
            // A type in System.Private.CoreLib itself.
            0x02 => self.name(SLOT_GET_TYPE_DEF_PROPS, extends),
            0x01 => self.name(SLOT_GET_TYPE_REF_PROPS, extends),
            _ => None,
        };
        matches!(name.as_deref(), Some("System.ValueType" | "System.Enum"))
    }

    unsafe fn name(&self, slot_index: usize, token: u32) -> Option<String> {
        let mut name = [0u16; 256];
        let mut length = 0u32;
        let hr = if slot_index == SLOT_GET_TYPE_REF_PROPS {
            let f: unsafe extern "system" fn(
                *mut c_void,
                u32,
                *mut u32,
                *mut u16,
                u32,
                *mut u32,
            ) -> HResult = transmute(slot(self.0, slot_index));
            let mut scope = 0u32;
            f(self.0, token, &mut scope, name.as_mut_ptr(), name.len() as u32, &mut length)
        } else {
            let f: unsafe extern "system" fn(
                *mut c_void,
                u32,
                *mut u16,
                u32,
                *mut u32,
                *mut u32,
                *mut u32,
            ) -> HResult = transmute(slot(self.0, slot_index));
            let (mut flags, mut extends) = (0u32, 0u32);
            f(
                self.0,
                token,
                name.as_mut_ptr(),
                name.len() as u32,
                &mut length,
                &mut flags,
                &mut extends,
            )
        };
        if hr < 0 {
            return None;
        }

        let length = (length as usize).min(name.len());
        let end = name[..length].iter().position(|&c| c == 0).unwrap_or(length);
        Some(String::from_utf16_lossy(&name[..end]))
    }
}

impl Drop for Metadata {
    fn drop(&mut self) {
        // SAFETY: the runtime gave this reference, and it is released once.
        unsafe { release(self.0) };
    }
}

unsafe fn release(object: *mut c_void) {
    let f: unsafe extern "system" fn(*mut c_void) -> u32 = transmute(slot(object, SLOT_RELEASE));
    f(object);
}

#[inline(always)]
unsafe fn slot(object: *mut c_void, index: usize) -> usize {
    *(*(object as *const *const usize)).add(index)
}
