// SPDX-License-Identifier: GPL-3.0-or-later
//! The C table kiln-core reads the game's files through (export `kiln_eml_boot_files_service`, an early getter like
//! kiln_eml_archive_service: it reads nothing and starts nothing). Its C side, MIT:
//! native/core/src/services/boot_files_eml.h. A handle's calls come one at a time; a panic in one is caught and said
//! as its reason.

use std::ffi::{c_char, c_void};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::path::PathBuf;
use std::sync::Mutex;

use super::{Answer, BootFiles};

pub const OK: i32 = 0;
pub const NOT_FOUND: i32 = 1;
pub const UNAVAILABLE: i32 = 2;
pub const INVALID: i32 = 3;

const VERSION: u32 = 1;
/// A query is a few names long (kiln.boot's own limit is far below this).
const QUERY_MAX: usize = 4096;

#[repr(C)]
pub struct KilnEmlBootFilesV1 {
    pub struct_size: u32,
    pub version: u32,
    /// Opens the files of the game in `game` whose executable is `<stem>.exe` (both UTF-8, NUL-terminated). Null when
    /// they cannot be read. `message` (of `capacity` bytes) receives which files are read, or why there are none.
    pub open: unsafe extern "C" fn(
        game: *const c_char,
        stem: *const c_char,
        message: *mut c_char,
        capacity: usize,
    ) -> *mut c_void,
    /// One query. OK: `*reply` is the result and `*value_bytes` its value's length; else `*reply` says why. The reply
    /// is the handle's and lives until its next call.
    pub query: unsafe extern "C" fn(
        handle: *mut c_void,
        query: *const c_char,
        query_bytes: usize,
        reply: *mut *const c_char,
        reply_bytes: *mut usize,
        value_bytes: *mut usize,
    ) -> i32,
    /// Bytes of the game's resources the handle holds for later queries.
    pub held_bytes: unsafe extern "C" fn(handle: *mut c_void) -> u64,
    /// Lets everything go. Null is allowed.
    pub close: unsafe extern "C" fn(handle: *mut c_void),
}

struct Handle {
    files: BootFiles,
    reply: String,
}

fn say(message: *mut c_char, capacity: usize, text: &str) {
    if message.is_null() || capacity == 0 {
        return;
    }
    let mut take = text.len().min(capacity - 1);
    while !text.is_char_boundary(take) {
        take -= 1;
    }
    // SAFETY: the caller gives `capacity` writable bytes and `take + 1 <= capacity`.
    unsafe {
        std::ptr::copy_nonoverlapping(text.as_ptr(), message.cast::<u8>(), take);
        *message.add(take) = 0;
    }
}

/// A NUL-terminated UTF-8 argument of at most 32 KiB.
unsafe fn text<'a>(pointer: *const c_char) -> Option<&'a str> {
    if pointer.is_null() {
        return None;
    }
    // SAFETY: the caller gives a NUL-terminated string that lives for the call.
    let bytes = unsafe { std::ffi::CStr::from_ptr(pointer) };
    (bytes.count_bytes() <= 32 << 10).then(|| bytes.to_str().ok()).flatten()
}

unsafe extern "C" fn open(game: *const c_char, stem: *const c_char, message: *mut c_char, capacity: usize) -> *mut c_void {
    // SAFETY: the table's contract for both strings.
    let (Some(game), Some(stem)) = (unsafe { text(game) }, unsafe { text(stem) }) else {
        say(message, capacity, "the game's folder or executable name is not valid text");
        return std::ptr::null_mut();
    };
    match catch_unwind(|| BootFiles::open(&PathBuf::from(game), stem)) {
        Ok(Ok(files)) => {
            say(message, capacity, files.which());
            Box::into_raw(Box::new(Mutex::new(Handle { files, reply: String::new() }))).cast()
        }
        Ok(Err(why)) => {
            say(message, capacity, &why);
            std::ptr::null_mut()
        }
        Err(_) => {
            say(message, capacity, "the reader of the game's files failed (a defect in kiln-eml)");
            std::ptr::null_mut()
        }
    }
}

unsafe extern "C" fn query(
    handle: *mut c_void,
    query: *const c_char,
    query_bytes: usize,
    reply: *mut *const c_char,
    reply_bytes: *mut usize,
    value_bytes: *mut usize,
) -> i32 {
    if handle.is_null() || query.is_null() || reply.is_null() || reply_bytes.is_null() || value_bytes.is_null() {
        return INVALID;
    }
    // SAFETY: a handle is what `open` returned and `close` has not taken.
    let handle = unsafe { &*handle.cast::<Mutex<Handle>>() };
    let mut handle = handle.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    // SAFETY: `query_bytes` readable bytes, per the table's contract.
    let asked = (query_bytes <= QUERY_MAX)
        .then(|| unsafe { std::slice::from_raw_parts(query.cast::<u8>(), query_bytes) })
        .and_then(|bytes| std::str::from_utf8(bytes).ok());
    let answer = match asked {
        None => Answer::Invalid,
        Some(asked) => catch_unwind(AssertUnwindSafe(|| handle.files.query(asked))).unwrap_or_else(|_| {
            Answer::Unavailable("the reader of the game's files failed on this query (a defect in kiln-eml)".into())
        }),
    };
    let (code, said, value) = match answer {
        Answer::Ok { envelope, value_bytes } => (OK, envelope, value_bytes),
        Answer::NotFound(why) => (NOT_FOUND, why, 0),
        Answer::Unavailable(why) => (UNAVAILABLE, why, 0),
        Answer::Invalid => (INVALID, String::new(), 0),
    };
    handle.reply = said;
    // SAFETY: the three out pointers were checked above.
    unsafe {
        *reply = handle.reply.as_ptr().cast();
        *reply_bytes = handle.reply.len();
        *value_bytes = value;
    }
    code
}

unsafe extern "C" fn held_bytes(handle: *mut c_void) -> u64 {
    if handle.is_null() {
        return 0;
    }
    // SAFETY: a handle is what `open` returned and `close` has not taken.
    let handle = unsafe { &*handle.cast::<Mutex<Handle>>() };
    handle.lock().unwrap_or_else(|poisoned| poisoned.into_inner()).files.held_bytes()
}

unsafe extern "C" fn close(handle: *mut c_void) {
    if handle.is_null() {
        return;
    }
    // SAFETY: `open` made the box, and the caller does not use the handle again.
    let handle = unsafe { Box::from_raw(handle.cast::<Mutex<Handle>>()) };
    let _ = catch_unwind(AssertUnwindSafe(|| drop(handle)));
}

static TABLE: KilnEmlBootFilesV1 = KilnEmlBootFilesV1 {
    struct_size: std::mem::size_of::<KilnEmlBootFilesV1>() as u32,
    version: VERSION,
    open,
    query,
    held_bytes,
    close,
};

#[unsafe(no_mangle)]
pub extern "C" fn kiln_eml_boot_files_service(min_version: u32) -> *const KilnEmlBootFilesV1 {
    if min_version > VERSION { std::ptr::null() } else { &TABLE }
}
