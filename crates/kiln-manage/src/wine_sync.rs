//! How Wine keeps a server's threads in step: ntsync, fsync, or neither.
//!
//! The game's threads take locks and wake each other thousands of times a second once a player is online. Wine hands
//! each of those to the kernel through `/dev/ntsync` (Linux 6.14) or through futexes ("fsync", the kernel call
//! `futex_waitv`, Linux 5.16). With neither, every one goes through `wineserver`, one process with one thread, and the
//! server made 10 to 30 steps a second with one player, instead of up to 60 (measured with GE-Proton 11-11 on Linux 6.8).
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

/// Whether this process, and so the Wine it starts, may use what fsync needs: the kernel call `futex_waitv` and files in
/// `/dev/shm`. Asked once.
pub fn fsync_check() -> Result<(), String> {
    static ANSWER: std::sync::OnceLock<Result<(), String>> = std::sync::OnceLock::new();
    ANSWER.get_or_init(ask_fsync).clone()
}

#[cfg(not(target_os = "linux"))]
fn ask_fsync() -> Result<(), String> {
    Err("needs Linux".into())
}

#[cfg(target_os = "linux")]
fn ask_fsync() -> Result<(), String> {
    // SAFETY: a raw system call without waiters and without memory: a kernel that has it refuses the arguments (EINVAL).
    fsync_answer(in_child(|| match unsafe { libc::syscall(libc::SYS_futex_waitv, std::ptr::null::<u8>(), 0, 0, std::ptr::null::<u8>(), 0) } {
        0 => 0,
        _ => std::io::Error::last_os_error().raw_os_error().unwrap_or(0),
    }))?;
    shared_memory(Path::new("/dev/shm"))
}

/// Runs `call` in a child process and returns its answer, None when that ended the child: a security filter may end a
/// program for a call instead of refusing it (systemd's `SystemCallFilter=` does). `call` must be async-signal-safe.
#[cfg(target_os = "linux")]
fn in_child(call: impl Fn() -> i32) -> Option<i32> {
    // SAFETY: the child makes system calls only and leaves with _exit; the parent waits for that child alone.
    unsafe {
        let pid = libc::fork();
        if pid == 0 {
            libc::_exit(call());
        }
        let mut st = 0;
        while pid > 0 && libc::waitpid(pid, &mut st, 0) < 0 {
            if std::io::Error::last_os_error().raw_os_error() != Some(libc::EINTR) {
                return Some(call()); // somebody else took the child's answer
            }
        }
        if pid < 0 { Some(call()) } else { libc::WIFEXITED(st).then(|| libc::WEXITSTATUS(st)) }
    }
}

/// Wine keeps its fsync objects in a file in `/dev/shm`. Where it can't make one it ends, and where the file finds no
/// room it hangs.
#[cfg(target_os = "linux")]
fn shared_memory(dir: &Path) -> Result<(), String> {
    use std::os::fd::AsRawFd;
    let f = dir.join(format!("kiln-fsync-check-{}", std::process::id()));
    let made = fs::OpenOptions::new().read(true).write(true).create_new(true).open(&f).and_then(|h| {
        // 65,536 objects; SAFETY: plain call on an open file.
        match unsafe { libc::posix_fallocate(h.as_raw_fd(), 0, 1 << 20) } {
            0 => Ok(()),
            e => Err(std::io::Error::from_raw_os_error(e)),
        }
    });
    let _ = fs::remove_file(&f);
    made.map_err(|e| format!("it needs room for files in {}: {e}", dir.display()))
}

/// What the answer to the call says (an errno; None: the filter ended the program that asked).
#[cfg(target_os = "linux")]
fn fsync_answer(errno: Option<i32>) -> Result<(), String> {
    match errno {
        // an old kernel, or the filter of a container that does not know the call yet: both answer this
        Some(libc::ENOSYS) => Err(format!(
            "no futex_waitv here: it needs Linux 5.16 or newer (this is {}) and, in a container, a filter that knows it (Docker's does since 20.10.18)",
            fs::read_to_string("/proc/sys/kernel/osrelease").map_or("unknown".into(), |v| v.trim().to_string())
        )),
        None | Some(libc::EPERM | libc::EACCES) => Err("a security filter, a container's or a systemd unit's, refuses futex_waitv".into()),
        _ => Ok(()),
    }
}

/// `WINEFSYNC` for every Wine call of an instance: on, except where fsync can't work. Wine itself falls back only on
/// ENOSYS (GE-Proton 9 turns fsync on under EPERM, and its waits then fail), and ends where `/dev/shm` refuses files.
pub fn fsync_default() -> &'static str {
    if fsync_check().is_ok() { "1" } else { "0" }
}

/// `WINEFSYNC` as Wine reads it: `atoi`, anything but 0 is on.
pub fn fsync_on(value: Option<&str>) -> bool {
    let v = value.unwrap_or_default().trim_start();
    let digits = v.strip_prefix(['-', '+']).unwrap_or(v);
    digits.bytes().take_while(u8::is_ascii_digit).any(|b| b != b'0')
}

/// A wineserver that runs in a prefix without ntsync, so that a Wine program there has to use its fsync setting.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Joined {
    pub pid: u32,
    pub has_fsync: bool,
}

impl Joined {
    /// `WINEFSYNC` for a program that joins it.
    pub fn fsync(&self) -> &'static str {
        if self.has_fsync { "1" } else { "0" }
    }
}

/// The wineserver a start in `prefix` would join now. What it uses is read from its open files, not from its
/// environment: `WINEFSYNC=1` does nothing where the kernel lacks the call.
pub fn joined(prefix: &Path) -> Option<Joined> {
    use crate::server::procs;
    let pid = procs::wineserver(prefix)?;
    (!procs::uses_ntsync(pid)).then(|| Joined { pid, has_fsync: procs::uses_fsync(pid) })
}

/// What this Wine build knows, from its `wineserver`: (ntsync, fsync). Some distros put a script around it, which tells
/// nothing: their Wine may have ntsync and has no fsync, which only Proton's and its relatives have.
fn known_to(wineserver: &Path) -> (bool, bool) {
    let Ok(b) = fs::read(wineserver) else { return (true, true) };
    if !b.starts_with(b"\x7fELF") {
        return (true, false);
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
    expected_in(&runner.wineserver, &inst.prefix, crate::wine::effective(inst, FSYNC_ENV).as_deref())
}

/// What a server started in `prefix` with this `wineserver` and this `WINEFSYNC` will use.
pub fn expected_in(wineserver: &Path, prefix: &Path, set: Option<&str>) -> Sync {
    let (has_ntsync, has_fsync) = known_to(wineserver);
    let ntsync = if has_ntsync { ntsync_check(Path::new(NTSYNC_DEVICE)) } else { Err("this Wine has none".into()) };
    let fsync = if !has_fsync {
        Err("this Wine has none; GE-Proton has it".into())
    } else {
        fsync_check().and_then(|()| match joined(prefix) {
            Some(j) if j.has_fsync => Ok(()),
            Some(j) => Err(format!("the wineserver that already runs in this prefix, pid {}, was started without it", j.pid)),
            None if fsync_on(set) => Ok(()),
            None => Err(format!("{FSYNC_ENV}={} turns it off", set.unwrap_or_default())),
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
        // the settings' own value, or that of a wineserver it joined (Runner::command)
        (Ok(()), Some(v)) if !fsync_on(Some(&v)) => {
            format!("this server was started with {FSYNC_ENV}={v}, because of its settings or of another program in its prefix; its log says which")
        }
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
        assert_eq!(fsync_answer(Some(libc::EINVAL)), Ok(()));
        assert_eq!(fsync_answer(Some(0)), Ok(()));
        let no_call = fsync_answer(Some(libc::ENOSYS)).unwrap_err();
        assert!(no_call.contains("5.16") && no_call.contains("20.10.18"), "an old Docker on a new kernel too: {no_call}");
        for refused in [Some(libc::EPERM), Some(libc::EACCES), None] {
            assert!(fsync_answer(refused).unwrap_err().contains("security filter"));
        }
    }

    #[test]
    fn a_filter_that_ends_the_caller_ends_only_the_child() {
        assert_eq!(in_child(|| libc::EINVAL), Some(libc::EINVAL));
        // SAFETY: SIGSYS to the child itself, as a filter's kill action sends it.
        assert_eq!(in_child(|| unsafe { libc::kill(libc::getpid(), libc::SIGSYS) }), None);
    }

    #[test]
    fn fsync_needs_files_in_shared_memory() {
        let d = std::env::temp_dir().join(format!("kiln-wine-shm-{}", std::process::id()));
        assert!(shared_memory(&d).unwrap_err().contains("it needs room for files in"), "no such folder");
        fs::create_dir_all(&d).unwrap();
        assert_eq!(shared_memory(&d), Ok(()));
        assert_eq!(fs::read_dir(&d).unwrap().count(), 0, "leaves nothing behind");
        fs::remove_dir_all(&d).unwrap();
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
        assert_eq!(is(b"#!/bin/sh\nexec wine"), (true, false), "a distro's script: no fsync promised");
        assert_eq!(known_to(&d.join("gone")), (true, true));
        fs::remove_dir_all(&d).unwrap();
    }

    #[test]
    fn a_running_server_says_why_it_has_no_fsync() {
        assert_eq!(why_not(Err("no call".into()), Some("0".into())), "no call");
        assert!(why_not(Ok(()), Some("0".into())).contains("started with WINEFSYNC=0"));
        assert!(why_not(Ok(()), None).contains("a restart takes it"));
        assert!(why_not(Ok(()), Some("1".into())).contains("a restart takes it"));
    }

    #[test]
    fn this_process_uses_neither() {
        assert!(running(std::process::id()).slow());
    }
}
