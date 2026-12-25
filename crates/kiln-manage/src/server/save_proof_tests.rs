//! Stops that hung after their save, from the logs of the two seen in the lab (2026-12-25), and what must not pass for one.
use super::*;

pub(crate) const WORLD: &str = "5f49938c-09b6-467a-8366-67560a2c04ec";

/// A world file as the game writes it: header, two blobs, the directory.
pub(crate) fn world(revision: u32, unix: u32) -> Vec<u8> {
    let blobs: [(&[u8], &[u8]); 2] = [(b"world_info", &[7; 100]), (b"base00", &[9; 300])];
    let mut b = vec![0u8; 0x30];
    b[..4].copy_from_slice(b"SV2C");
    b[0x0C..0x1C].copy_from_slice(&[0x8c, 0x93, 0x49, 0x5f, 0xb6, 0x09, 0x7a, 0x46, 0x83, 0x66, 0x67, 0x56, 0x0a, 0x2c, 0x04, 0xec]);
    b[0x1C..0x20].copy_from_slice(&revision.to_le_bytes());
    b[0x20..0x24].copy_from_slice(&unix.to_le_bytes());
    let mut offsets = Vec::new();
    for (_, data) in blobs {
        offsets.push(b.len() as u32);
        b.extend_from_slice(data);
    }
    let at = b.len() as u32;
    b.extend_from_slice(&[0; 40]);
    let mut name = 20 * blobs.len() as u32;
    for (i, (n, data)) in blobs.iter().enumerate() {
        for v in [name - 20 * i as u32, n.len() as u32, offsets[i], data.len() as u32, 0xABCD] {
            b.extend_from_slice(&v.to_le_bytes());
        }
        name += n.len() as u32;
    }
    blobs.iter().for_each(|(n, _)| b.extend_from_slice(n));
    let size = b.len() as u32;
    b[0x08..0x0C].copy_from_slice(&size.to_le_bytes());
    b[0x28..0x2C].copy_from_slice(&at.to_le_bytes());
    b[0x2C..0x30].copy_from_slice(&2u32.to_le_bytes());
    b
}

pub(crate) const RUNNING: &str = "[I 00:00:18,003] [game_server] Switching state from LoadEcsScene to Run after 541.15 ms\n\
    [I 00:02:06,101] [server] Bad Performance 17,439 us (peak: 35,912 us)\n";
pub(crate) const BEGAN: &str = "[I 00:02:06,166] [app] Trigger gameflow shutdown, exit: Ctrl_C\n\
    [I 00:02:06,167] [app] start destruction step StartGame\n\
    [I 00:02:06,190] [game_server] Switching state from Run to Shutdown after 108.19 s\n";
pub(crate) const LEFT: &str = "[I 00:02:06,319] [game_server] Switching state from Shutdown to Destroy after 128.45 ms\n\
    [I 00:02:06,877] [app] start destruction step Init_SaveDataSystem\n";
pub(crate) const STEAM: &str = "[I 00:02:07,042] [app] start destruction step Init_AsyncIoSystem\n\
    [I 00:02:07,042] [app] start destruction step Init_Steamworks\n";
pub(crate) const KILN_BEGAN: &str = "[I 09:14:20.135] [service:kiln-saves.dll] saves: shutdown begins (the game's shutdown line, 0 ms ago): a world \
    write waits for Kiln.Saves' writer until 6000 ms after that at the latest\n";
const KILN_AUTOSAVE: &str = "[I 09:14:02.050] [service:kiln-saves.dll] saves: world written: revision 17, world0.ksd, header ok (rev 17, 1798190042), \
    37.1 ms after the request (autosave save #8, Save2Thread 628)\n";
pub(crate) const KILN_WRITTEN: &str = "[I 09:14:20.195] [service:kiln-saves.dll] saves: world written: revision 18, world0.ksd, header ok (rev 18, \
    1798190060), 20.1 ms after the request (shutdown save #11, Save2Thread 628)\n";

pub(crate) struct Server {
    pub dir: PathBuf,
}

impl Server {
    pub fn new(name: &str) -> Self {
        let dir = std::env::temp_dir().join(format!("km-save-proof-{name}-{}", crate::util::uuid_v4().unwrap()));
        for d in ["savegame/backup", "logs", "kiln/logs"] {
            std::fs::create_dir_all(dir.join(d)).unwrap();
        }
        let s = Self { dir };
        s.game(RUNNING);
        s.world(17, 1798190042);
        s
    }

    pub fn log(&self) -> PathBuf {
        self.dir.join("logs/enshrouded_server.log")
    }

    fn append(&self, p: PathBuf, text: &str) {
        use std::io::Write;
        std::fs::OpenOptions::new().create(true).append(true).open(p).unwrap().write_all(text.as_bytes()).unwrap();
    }

    pub fn game(&self, text: &str) {
        self.append(self.log(), text);
    }

    pub fn kiln(&self, text: &str) {
        self.append(self.dir.join("kiln/logs/kiln.log"), text);
    }

    pub fn world(&self, revision: u32, unix: u32) {
        std::fs::write(self.dir.join("savegame/world0.ksd"), world(revision, unix)).unwrap();
    }

    fn manifest(&self, name: &str) {
        let d = self.dir.join("kiln/data/worlds").join(WORLD).join("manifests");
        std::fs::create_dir_all(&d).unwrap();
        std::fs::write(d.join(name), b"{}").unwrap();
    }

    fn watch(&self) -> Watch {
        Watch::running(&self.dir, self.dir.join("savegame"), self.log())
    }
}

impl Drop for Server {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.dir);
    }
}

/// The two hangs: with Kiln's line, and for a server without Kiln by the game's log and the file.
#[test]
fn a_save_the_logs_and_the_file_agree_on_is_proven() {
    for kiln in [true, false] {
        let s = Server::new("proven");
        if kiln {
            s.kiln(KILN_AUTOSAVE);
        }
        let mut w = s.watch();
        assert_eq!(w.proven(), None, "a running server");
        s.game(BEGAN);
        if kiln {
            s.kiln(KILN_BEGAN);
        }
        w.look();
        assert_eq!(w.proven(), None, "before the save");
        s.world(18, 1798190060);
        if kiln {
            s.kiln(KILN_WRITTEN);
        }
        w.look();
        assert_eq!(w.proven(), None, "the game still is in its Shutdown state");
        s.game(LEFT);
        w.look();
        let p = w.proven().expect("saved");
        assert_eq!((p.world.as_str(), p.revision, p.unix), (WORLD, 18, 1798190060));
        assert_eq!(p.text(), format!("world0.ksd, revision 18, {}, 2026-12-25 09:14:20Z", crate::util::human_size(p.bytes)));
        assert!(p.hung_text().starts_with("the world is saved (world0.ksd, revision 18, ") && p.hung_text().ends_with("so Kiln ended it"), "{}", p.hung_text());
    }
}

/// A second stop, after one that was given up on: Kiln's line still proves the save, the file alone does not.
#[test]
fn a_watch_that_comes_late_needs_kilns_line() {
    for kiln in [true, false] {
        let s = Server::new("late");
        s.game(&format!("{BEGAN}{LEFT}{STEAM}"));
        s.world(18, 1798190060);
        if kiln {
            s.kiln(&format!("{KILN_AUTOSAVE}{KILN_BEGAN}{KILN_WRITTEN}"));
        }
        assert_eq!(s.watch().proven().is_some(), kiln);
    }
}

#[test]
fn what_is_not_this_stops_whole_save_is_not_proven() {
    // (what happens before the stop, what the stop does)
    type Case = (&'static str, fn(&Server), fn(&Server));
    let nothing: fn(&Server) = |_| {};
    let cases: [Case; 13] = [
        ("no save at all", nothing, |s| s.game(LEFT)),
        ("Kiln: only the autosave was written", nothing, |s| { s.kiln(KILN_BEGAN); s.kiln(KILN_AUTOSAVE); s.game(LEFT) }),
        ("Kiln: the last write failed", nothing, |s| {
            s.kiln(KILN_BEGAN);
            s.kiln(KILN_WRITTEN);
            s.kiln("[W 09:14:21.000] [service:kiln-saves.dll] saves: world write #12 FAILED (result 11, shutdown save #11); the game retries\n");
            s.world(18, 1798190060);
            s.game(LEFT)
        }),
        ("Kiln: the file is another revision", nothing, |s| { s.kiln(KILN_BEGAN); s.kiln(KILN_WRITTEN); s.game(LEFT) }),
        ("Kiln: the file is of another time", nothing, |s| { s.kiln(KILN_BEGAN); s.kiln(KILN_WRITTEN); s.world(18, 1798190061); s.game(LEFT) }),
        ("Kiln: its writer was behind", nothing, |s| {
            s.kiln(KILN_BEGAN);
            s.kiln("[W 09:14:20.190] [service:kiln-saves.dll] saves: the world write of revision 18 waited 5900 ms for Kiln.Saves' writer and went \
                ahead for the shutdown (staging 3 of 4 on disk); a crash before the writer finishes loads an older generation of mod data\n");
            s.kiln(KILN_WRITTEN);
            s.world(18, 1798190060);
            s.game(LEFT)
        }),
        ("the mods' data of the revision is missing", |s| s.manifest("0000000017-1798190042.json"), |s| {
            s.kiln(KILN_BEGAN);
            s.kiln(KILN_WRITTEN);
            s.world(18, 1798190060);
            s.game(LEFT)
        }),
        ("a mod that writes Kiln's words", nothing, |s| {
            s.kiln(KILN_BEGAN);
            s.kiln(&KILN_WRITTEN.replace("[service:kiln-saves.dll]", "[mod:x] [service:kiln-saves.dll]"));
            s.world(18, 1798190060);
            s.game("[I 00:02:16,319] [game_server] Switching state from Shutdown to Destroy after 10.01 s\n")
        }),
        ("the game: a save failed", nothing, |s| {
            s.world(18, 1798190060);
            s.game("[W 00:02:06,200] [server] Failed to Save. Retry 1\n");
            s.game(LEFT)
        }),
        ("the game: it gave up waiting", nothing, |s| {
            s.world(18, 1798190060);
            s.game("[I 00:02:16,319] [game_server] Switching state from Shutdown to Destroy after 10.01 s\n")
        }),
        ("the game: a time nobody knows", nothing, |s| {
            s.world(18, 1798190060);
            s.game("[I 00:02:16,319] [game_server] Switching state from Shutdown to Destroy after 2 min\n")
        }),
        ("the file is cut", nothing, |s| {
            s.kiln(KILN_BEGAN);
            s.kiln(KILN_WRITTEN);
            let w = world(18, 1798190060);
            std::fs::write(s.dir.join("savegame/world0.ksd"), &w[..w.len() - 1]).unwrap();
            s.game(LEFT)
        }),
        ("the file is another world's", nothing, |s| {
            let mut w = world(18, 1798190060);
            w[0x0C] ^= 1;
            std::fs::write(s.dir.join("savegame/world0.ksd"), w).unwrap();
            s.game(LEFT)
        }),
    ];
    for (what, before, stop) in cases {
        let s = Server::new("unproven");
        before(&s);
        let mut w = s.watch();
        s.game(BEGAN);
        stop(&s);
        s.game(STEAM);
        w.look();
        assert_eq!(w.seen.step.as_deref(), Some(STEAM_STEP), "{what}: the logs were read");
        assert_eq!(w.proven(), None, "{what}");
    }
}

#[test]
fn the_mods_data_counts_committed_or_pending() {
    for name in ["0000000018-1798190060.json", "0000000018.pending.json"] {
        let s = Server::new("data");
        s.manifest("0000000017-1798190042.json");
        let mut w = s.watch();
        s.game(BEGAN);
        s.kiln(KILN_BEGAN);
        s.world(18, 1798190060);
        s.kiln(KILN_WRITTEN);
        s.game(LEFT);
        w.look();
        assert_eq!(w.proven(), None);
        s.manifest(name);
        assert!(w.proven().is_some(), "{name}");
    }
}

#[test]
fn a_world_file_is_whole_or_nothing() {
    let s = Server::new("whole");
    let f = s.dir.join("savegame/world0.ksd");
    let good = world(18, 1798190060);
    assert_eq!(whole_world(&f).unwrap().revision, 17);
    for cut in [0, 3, 0x2F, 0x30, good.len() / 2, good.len() - 1] {
        std::fs::write(&f, &good[..cut]).unwrap();
        assert_eq!(whole_world(&f), None, "cut at {cut}");
    }
    let mut long = good.clone();
    long.push(0);
    std::fs::write(&f, long).unwrap();
    assert_eq!(whole_world(&f), None, "longer than its header says");
    let at = u32::from_le_bytes(good[0x28..0x2C].try_into().unwrap()) as usize;
    for (what, at, v) in [("the directory lies outside", 0x28, u32::MAX), ("too many blobs", 0x2C, 1000), ("no blob", 0x2C, 0), ("a blob outside", at + 40 + 12, 1 << 20)] {
        let mut b = good.clone();
        b[at..at + 4].copy_from_slice(&u32::to_le_bytes(v));
        std::fs::write(&f, b).unwrap();
        assert_eq!(whole_world(&f), None, "{what}");
    }
    std::fs::write(&f, good).unwrap();
    assert_eq!(whole_world(&f).unwrap().revision, 18);
}

/// Follows a stop on a thread of its own while `during` plays the server.
fn follow(s: &Server, timeout: Duration, quiet: Duration, during: impl FnOnce(&std::sync::atomic::AtomicBool)) -> (End, Duration) {
    use std::sync::atomic::{AtomicBool, Ordering};
    let alive = AtomicBool::new(true);
    std::thread::scope(|sc| {
        let mut w = s.watch();
        w.quiet = quiet;
        let t0 = Instant::now();
        let alive = &alive;
        let h = sc.spawn(move || (wait_end(&|| alive.load(Ordering::SeqCst), &mut w, timeout), t0.elapsed()));
        during(alive);
        h.join().unwrap()
    })
}

fn saved_stop(s: &Server) {
    s.game(BEGAN);
    s.kiln(KILN_BEGAN);
    s.world(18, 1798190060);
    s.kiln(KILN_WRITTEN);
    s.game(LEFT);
}

#[test]
fn a_hang_after_the_save_ends_the_wait_once_it_is_quiet() {
    let s = Server::new("hang");
    let quiet = Duration::from_millis(2500);
    let (end, took) = follow(&s, Duration::from_secs(60), quiet, |_| {
        saved_stop(&s);
        s.game(STEAM);
        // something still writes: the wait starts again
        std::thread::sleep(Duration::from_millis(1500));
        s.kiln("[I 09:14:22.000] [mod:x] still here\n");
    });
    assert!(matches!(&end, End::Hung(p) if p.revision == 18), "{end:?}");
    assert!(took >= Duration::from_millis(1500) + quiet && took < Duration::from_secs(30), "{took:?}");
}

#[test]
fn only_a_hang_in_steams_shutdown_cuts_the_wait_short() {
    // saved, but somewhere else in the shutdown: the whole time, then the save is said
    let s = Server::new("elsewhere");
    let (end, took) = follow(&s, Duration::from_secs(4), Duration::ZERO, |_| saved_stop(&s));
    assert!(matches!(&end, End::Late(Some(p)) if p.revision == 18), "{end:?}");
    assert!(took >= Duration::from_secs(4));
    // not saved: the whole time, and no word about a save
    let s = Server::new("unsaved");
    let (end, took) = follow(&s, Duration::from_secs(4), Duration::ZERO, |_| s.game(&format!("{BEGAN}{LEFT}{STEAM}")));
    assert_eq!(end, End::Late(None));
    assert!(took >= Duration::from_secs(4));
}

#[test]
fn a_server_that_ends_by_itself_is_no_hang() {
    let s = Server::new("clean");
    let (end, took) = follow(&s, Duration::from_secs(30), Duration::from_secs(20), |alive| {
        saved_stop(&s);
        s.game(STEAM);
        std::thread::sleep(Duration::from_millis(300));
        alive.store(false, std::sync::atomic::Ordering::SeqCst);
    });
    assert_eq!(end, End::Itself);
    assert!(took < Duration::from_secs(10), "{took:?}");
}

/// A start empties the log or puts a new one there: the run before never speaks for this one.
#[test]
fn a_start_does_not_read_the_run_before() {
    let s = Server::new("start");
    saved_stop(&s);
    s.game(STEAM);
    let mut w = Watch::starting(&s.dir, s.dir.join("savegame"), s.log());
    assert!(!w.seen.began && w.proven().is_none());
    std::fs::write(s.log(), RUNNING).unwrap();
    std::fs::remove_file(s.dir.join("kiln/logs/kiln.log")).unwrap();
    w.look();
    assert!(!w.seen.began);
    s.game(BEGAN);
    s.kiln(KILN_BEGAN);
    s.world(19, 1798190100);
    s.kiln(&KILN_WRITTEN.replace("revision 18", "revision 19").replace("rev 18", "rev 19").replace("1798190060", "1798190100"));
    s.game(LEFT);
    w.look();
    assert_eq!(w.proven().map(|p| p.revision), Some(19), "{:?}", w.seen);
}

#[test]
fn the_note_is_about_the_last_run_only() {
    let s = Server::new("note");
    let run_log = s.dir.join("srv.run.log");
    assert_eq!(read_note(&run_log, &s.log()), None);
    let save = whole_world(&s.dir.join("savegame/world0.ksd")).unwrap();
    write_note(&run_log, &save);
    assert!(s.dir.join("srv.run.hung-stop.json").is_file());
    let n = read_note(&run_log, &s.log()).expect("the last run");
    assert_eq!(n.save, save);
    assert!(n.text().starts_with("the world is saved (world0.ksd, revision 17, "), "{}", n.text());
    // the game wrote its log again since: another run
    let later = std::fs::File::options().append(true).open(s.log()).unwrap();
    later.set_modified(SystemTime::now() + Duration::from_secs(60)).unwrap();
    assert_eq!(read_note(&run_log, &s.log()), None);
    clear_note(&run_log);
    assert!(!note_path(&run_log).exists());
}

#[test]
fn the_games_durations() {
    let d = game_duration;
    assert_eq!(d("128.45 ms"), Some(Duration::from_micros(128_450)));
    assert_eq!(d("693.00 us"), Some(Duration::from_micros(693)));
    assert_eq!(d("10.02 s"), Some(Duration::from_millis(10_020)));
    for t in ["", "5", "x ms", "-1 s", "1 h"] {
        assert_eq!(d(t), None, "{t:?}");
    }
}
