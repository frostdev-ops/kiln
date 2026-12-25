//! How Wine keeps a server's threads in step: ntsync, fsync, or neither.
//!
//! The game's threads take locks and wake each other thousands of times a second once a player is online. Wine hands
//! each of those to the kernel through `/dev/ntsync` (Linux 6.14) or through futexes ("fsync", the kernel call
//! `futex_waitv`, Linux 5.16). With neither, every one goes through `wineserver`, one process with one thread, and the
//! server reaches 10 to 20 steps a second instead of up to 60 (measured with GE-Proton 11-11 on Linux 6.8).
//!
//! GE-Proton takes ntsync when it can and fsync only when `WINEFSYNC=1` asks for it, which its `proton` script does and
//! Kiln, which calls its wine directly, does in [`crate::wine::env`]. [`expected`] says what a start will use and
//! [`running`] what a server uses; every place that tells the user prints [`Sync::text`].
use crate::server::instance::Instance;
use crate::wine::Runner;
use std::fs;
use std::path::Path;

/// The variable that asks GE-Proton's Wine for fsync (a number; 0 is off).
pub const FSYNC_ENV: &str = "WINEFSYNC";
pub const NTSYNC_DEVICE: &str = "/dev/ntsync";

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Sync {
    Ntsync,
    Fsync,
    /// Neither, and why.
    Neither { ntsync: String, fsync: String },
}

impl Sync {
    pub fn slow(&self) -> bool {
        matches!(self, Sync::Neither { .. })
    }

    /// The one line for the user.
    pub fn text(&self) -> String {
        match self {
            Sync::Ntsync => format!("Wine uses ntsync ({NTSYNC_DEVICE})"),
            Sync::Fsync => "Wine uses fsync".into(),
            Sync::Neither { ntsync, fsync } => {
                format!("Wine uses neither ntsync nor fsync: the server will be slow with players online (ntsync: {ntsync}; fsync: {fsync})")
            }
        }
    }
}

/// Opens /dev/ntsync read-write (what Wine does) and closes it again.
pub fn ntsync_check(path: &Path) -> Result<(), String> {
    let md = fs::metadata(path).map_err(|_| format!("no {}, which needs Linux 6.14 or newer and its ntsync module", path.display()))?;
    #[cfg(unix)]
    if !std::os::unix::fs::FileTypeExt::is_char_device(&md.file_type()) {
        return Err(format!("{} is not a character device", path.display()));
    }
    #[cfg(not(unix))]
    let _ = md;
    fs::OpenOptions::new().read(true).write(true).open(path).map(drop).map_err(|e| {
        format!("{} not usable ({e}): Wine needs read-write access (udev rule KERNEL==\"ntsync\", MODE=\"0666\")", path.display())
    })
}

/// Whether this process, and so the Wine it starts, may call `futex_waitv`.
#[cfg(target_os = "linux")]
pub fn fsync_check() -> Result<(), String> {
    // SAFETY: no waiters, no memory: a kernel that has the call refuses the arguments (EINVAL).
    let r = unsafe { libc::syscall(libc::SYS_futex_waitv, std::ptr::null::<u8>(), 0, 0, std::ptr::null::<u8>(), 0) };
    fsync_answer(if r == 0 { 0 } else { std::io::Error::last_os_error().raw_os_error().unwrap_or(0) })
}

#[cfg(not(target_os = "linux"))]
pub fn fsync_check() -> Result<(), String> {
    Err("needs Linux".into())
}

#[cfg(target_os = "linux")]
fn fsync_answer(errno: i32) -> Result<(), String> {
    match errno {
        // an old kernel, or the filter of a Docker that does not know the call yet: both answer this
        libc::ENOSYS => Err("no futex_waitv, which needs Linux 5.16 or newer and, in a container, Docker 20.10.18 or newer".into()),
        libc::EPERM | libc::EACCES => Err("a security filter refuses futex_waitv; Docker 20.10.18 and newer allow it".into()),
        _ => Ok(()),
    }
}

/// `WINEFSYNC` for every Wine call of an instance: on, except where the kernel call is refused. GE-Proton 9 looks for
/// ENOSYS alone and turns fsync on where a container's filter answers EPERM, and its waits then fail.
pub fn fsync_default() -> &'static str {
    if fsync_check().is_ok() { "1" } else { "0" }
}

/// `WINEFSYNC` as Wine reads it: `atoi`, anything but 0 is on.
pub fn fsync_on(value: Option<&str>) -> bool {
    let v = value.unwrap_or_default().trim_start();
    let digits = v.strip_prefix(['-', '+']).unwrap_or(v);
    digits.bytes().take_while(u8::is_ascii_digit).any(|b| b != b'0')
}

/// What this Wine build knows, from its `wineserver`: (ntsync, fsync). A script around it (some distros) tells nothing:
/// both true, and Wine then does what it can.
fn known_to(wineserver: &Path) -> (bool, bool) {
    let Ok(b) = fs::read(wineserver) else { return (true, true) };
    if !b.starts_with(b"\x7fELF") {
        return (true, true);
    }
    let has = |needle: &[u8]| b.windows(needle.len()).any(|w| w == needle);
    (has(NTSYNC_DEVICE.as_bytes()), has(FSYNC_ENV.as_bytes()))
}

fn choose(ntsync: Result<(), String>, fsync: Result<(), String>) -> Sync {
    match (ntsync, fsync) {
        (Ok(()), _) => Sync::Ntsync,
        (_, Ok(())) => Sync::Fsync,
        (Err(ntsync), Err(fsync)) => Sync::Neither { ntsync, fsync },
    }
}

/// What a start of this instance will use.
pub fn expected(runner: &Runner, inst: &Instance) -> Sync {
    let (has_ntsync, has_fsync) = known_to(&runner.wineserver);
    let ntsync = if has_ntsync { ntsync_check(Path::new(NTSYNC_DEVICE)) } else { Err("this Wine has none".into()) };
    let fsync = if !has_fsync {
        Err("this Wine has none; GE-Proton has it".into())
    } else {
        fsync_check().and_then(|()| {
            let v = crate::wine::effective(inst, FSYNC_ENV);
            if fsync_on(v.as_deref()) { Ok(()) } else { Err(format!("{FSYNC_ENV}={} turns it off", v.unwrap_or_default())) }
        })
    };
    choose(ntsync, fsync)
}

/// What a running server uses (`pid`: its process).
pub fn running(pid: u32) -> Sync {
    use crate::server::procs;
    if procs::uses_ntsync(pid) {
        return Sync::Ntsync;
    }
    if procs::uses_fsync(pid) {
        return Sync::Fsync;
    }
    let ntsync = ntsync_check(Path::new(NTSYNC_DEVICE));
    Sync::Neither { ntsync: why_not(ntsync, None), fsync: why_not(fsync_check(), procs::env_value(pid, FSYNC_ENV)) }
}

/// Why a running server lacks one of them: this machine has none, the server's own variable is off, else it was
/// started without (by an older Kiln, say).
fn why_not(check: Result<(), String>, set: Option<String>) -> String {
    match (check, set) {
        (Err(e), _) => e,
        (Ok(()), Some(v)) if !fsync_on(Some(&v)) => format!("{FSYNC_ENV}={v} turns it off"),
        (Ok(()), _) => "this server was started without it; a restart takes it when its Wine has it".into(),
    }
}

#[cfg(all(test, target_os = "linux"))]
mod tests {
    use super::*;

    #[test]
    fn ntsync_needs_the_device() {
        assert!(ntsync_check(Path::new("/nonexistent/ntsync")).unwrap_err().contains("6.14"));
        assert!(ntsync_check(Path::new("/proc/self/status")).unwrap_err().contains("not a character device"));
    }

    #[test]
    fn a_refused_futex_waitv_is_told_from_one_that_answers() {
        assert_eq!(fsync_answer(libc::EINVAL), Ok(()));
        assert_eq!(fsync_answer(0), Ok(()));
        let no_call = fsync_answer(libc::ENOSYS).unwrap_err();
        assert!(no_call.contains("5.16") && no_call.contains("Docker 20.10.18"), "an old Docker on a new kernel too: {no_call}");
        assert!(fsync_answer(libc::EPERM).unwrap_err().contains("security filter"));
    }

    #[test]
    fn the_variable_reads_as_atoi() {
        for on in ["1", " 1", "2", "01", "1x", "-1"] {
            assert!(fsync_on(Some(on)), "{on}");
        }
        for off in [None, Some(""), Some("0"), Some("00"), Some("on"), Some("x1")] {
            assert!(!fsync_on(off), "{off:?}");
        }
    }

    #[test]
    fn ntsync_first_then_fsync_then_a_warning_with_both_reasons() {
        let no = |s: &str| Err(s.to_string());
        assert_eq!(choose(Ok(()), Ok(())), Sync::Ntsync);
        assert_eq!(choose(Ok(()), no("b")), Sync::Ntsync);
        assert_eq!(choose(no("a"), Ok(())), Sync::Fsync);
        let slow = choose(no("a"), no("b"));
        assert!(slow.slow() && !Sync::Fsync.slow() && !Sync::Ntsync.slow());
        assert_eq!(slow.text(), "Wine uses neither ntsync nor fsync: the server will be slow with players online (ntsync: a; fsync: b)");
    }

    #[test]
    fn a_wine_without_them_is_known_by_its_wineserver() {
        let d = std::env::temp_dir().join(format!("kiln-wine-sync-{}", std::process::id()));
        fs::create_dir_all(&d).unwrap();
        let f = d.join("wineserver");
        let is = |bytes: &[u8]| {
            fs::write(&f, bytes).unwrap();
            known_to(&f)
        };
        assert_eq!(is(b"\x7fELF..\0/dev/ntsync\0WINEFSYNC\0"), (true, true));
        assert_eq!(is(b"\x7fELF..\0/dev/ntsync\0"), (true, false));
        assert_eq!(is(b"\x7fELF.."), (false, false));
        assert_eq!(is(b"#!/bin/sh\nexec wine"), (true, true), "a script tells nothing");
        assert_eq!(known_to(&d.join("gone")), (true, true));
        fs::remove_dir_all(&d).unwrap();
    }

    #[test]
    fn a_running_server_says_why_it_has_no_fsync() {
        assert_eq!(why_not(Err("no call".into()), Some("0".into())), "no call");
        assert_eq!(why_not(Ok(()), Some("0".into())), "WINEFSYNC=0 turns it off");
        assert!(why_not(Ok(()), None).contains("a restart takes it"));
        assert!(why_not(Ok(()), Some("1".into())).contains("a restart takes it"));
    }

    #[test]
    fn this_process_uses_neither() {
        assert!(running(std::process::id()).slow());
    }
}
