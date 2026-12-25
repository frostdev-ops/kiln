//! (0.2.0-dev.33.35) Whether a stopping server's save is safely on disk, so that a game that hangs afterwards can be
//! ended without a warning about the save.
//!
//! On Linux a server now and then hangs after its save, while it takes Steam down (docs/kiln/kilnctl.md, "A stop that
//! hangs"). Time alone never proves a save. [`Watch::proven`] needs all of these:
//! - the game began its shutdown and left its `Shutdown` state, which ends when no save is pending or running, or after
//!   10 s (docs/re/saves.md, serverShutdown);
//! - this stop's save is the one on disk. With Kiln: its own line about the last world write says so, with the revision
//!   and time the world file has now. Without: the state took less than those 10 s, no save failed, and the file's
//!   revision is higher than before the stop;
//! - the world file is whole: the length its header names (the game writes it from the start to the end, in place) and a
//!   directory at its end whose entries lie inside it;
//! - the mods' data of that revision is there too, when Kiln.Saves keeps some for this world.
//!
//! [`Watch::nothing_left`] says when waiting longer has no use: the save is proven, the game is at its last step but one
//! (Steam; the save system, the world, the resources and the file system are down by then) and no log, save or state file
//! has changed for [`QUIET`].
use super::console::split_game_line;
use serde::{Deserialize, Serialize};
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime};

/// How long nothing may change before a game that hangs in Steam's shutdown is ended. Everything that still writes comes
/// before that step and is bounded: mods' `OnUnload` 5 s, Kiln.Saves' writer 6 s, the game's own save 10 s. Only the exit
/// steps of Kiln and of the mod loaders come after it, and those can't run while the step hangs. It takes 0.2 s when it
/// works; Steam itself reports a stall after 15 s.
pub const QUIET: Duration = Duration::from_secs(30);

/// The game stops waiting for its saves after 10 s in the `Shutdown` state, finished or not.
const SAVE_LIMIT: Duration = Duration::from_secs(9);
/// The game's destruction step that hangs.
const STEAM_STEP: &str = "Init_Steamworks";
const READ_AT_ONCE: u64 = 8 << 20;
/// A longer directory is not one the game wrote (native/services/saves/save_budget.h has the same limit).
const DIRECTORY_MAX: u64 = 1 << 20;

/// A whole world file.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Saved {
    pub file: PathBuf,
    /// The world's id, as Kiln.Saves names its folder.
    pub world: String,
    pub revision: u32,
    /// When the game wrote it (UTC seconds, from its header).
    pub unix: u32,
    pub bytes: u64,
}

impl Saved {
    /// `world0.ksd, revision 18, 41.9 KB, 2026-12-25 09:14:20Z`
    pub fn text(&self) -> String {
        format!(
            "{}, revision {}, {}, {}",
            self.file.file_name().unwrap_or_default().to_string_lossy(),
            self.revision,
            crate::util::human_size(self.bytes),
            crate::util::fmt_utc(SystemTime::UNIX_EPOCH + Duration::from_secs(self.unix.into()))
        )
    }

    /// What every place says about such a stop.
    pub fn hung_text(&self) -> String {
        format!("the world is saved ({}). The game then hung while shutting down, so Kiln ended it", self.text())
    }
}

/// A world file, when it is whole. The header: `SV2C`, `+0x08` file size, `+0x0C` world id, `+0x1C` revision, `+0x20` UTC
/// seconds, `+0x28` directory offset, `+0x2C` blob count. The directory: 40 bytes, 20 bytes a blob {name offset from the
/// entry, name length, blob offset, size, checksum}, the names (docs/re/saves.md).
pub fn whole_world(file: &Path) -> Option<Saved> {
    let mut f = std::fs::File::open(file).ok()?;
    let bytes = f.metadata().ok()?.len();
    let mut head = [0u8; 0x30];
    f.read_exact(&mut head).ok()?;
    let u32_at = |b: &[u8], at: usize| u32::from_le_bytes([b[at], b[at + 1], b[at + 2], b[at + 3]]);
    let (stored, at, count) = (u64::from(u32_at(&head, 0x08)), u64::from(u32_at(&head, 0x28)), u64::from(u32_at(&head, 0x2C)));
    if &head[..4] != b"SV2C" || stored != bytes || at < head.len() as u64 || at >= bytes {
        return None;
    }
    let length = bytes - at;
    if !(40..=DIRECTORY_MAX).contains(&length) || count == 0 || count > (length - 40) / 20 {
        return None;
    }
    f.seek(SeekFrom::Start(at)).ok()?;
    let mut dir = vec![0u8; length as usize];
    f.read_exact(&mut dir).ok()?;
    for i in 0..count {
        let e = 40 + 20 * i;
        let n = |k: u64| u64::from(u32_at(&dir, (e + k) as usize));
        if e + n(0) + n(4) > length || n(8) + n(12) > at {
            return None;
        }
    }
    Some(Saved {
        file: file.to_path_buf(),
        world: crate::saves::archive::read_sv2c_guid(file)?,
        revision: u32_at(&head, 0x1C),
        unix: u32_at(&head, 0x20),
        bytes,
    })
}

/// The world file of a save folder: the newest `world<N>.ksd` (a dedicated server has one).
fn world_file(save_dir: &Path) -> Option<PathBuf> {
    let is_world = |n: &str| n.strip_prefix("world").and_then(|n| n.strip_suffix(".ksd")).is_some_and(|n| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()));
    std::fs::read_dir(save_dir)
        .ok()?
        .flatten()
        .filter(|e| e.file_name().to_str().is_some_and(is_world))
        .filter_map(|e| Some((e.metadata().ok().filter(|m| m.is_file())?.modified().ok()?, e.path())))
        .max()
        .map(|(_, p)| p)
}

/// The new whole lines of a log. A log that another file replaced, or that was emptied, is read from its start.
struct Tail {
    path: PathBuf,
    id: Option<(u64, u64)>,
    at: u64,
    rest: Vec<u8>,
}

impl Tail {
    fn new(path: PathBuf, from_start: bool) -> Self {
        let md = std::fs::metadata(&path).ok();
        let at = if from_start { 0 } else { md.as_ref().map_or(0, |m| m.len()) };
        Self { id: md.as_ref().and_then(super::game::file_id), path, at, rest: Vec::new() }
    }

    fn each(&mut self, mut line: impl FnMut(&str)) {
        while let Ok(new) = self.read()
            && !new.is_empty()
        {
            self.rest.extend_from_slice(&new);
            let Some(end) = self.rest.iter().rposition(|&b| b == b'\n') else { continue };
            let whole: Vec<u8> = self.rest.drain(..=end).collect();
            String::from_utf8_lossy(&whole).lines().for_each(|l| line(l.trim_end_matches('\r')));
        }
    }

    fn read(&mut self) -> std::io::Result<Vec<u8>> {
        let file = std::fs::File::open(&self.path);
        if file.is_err() {
            (self.id, self.at) = (None, 0); // gone: the next one is read from its start
        }
        let mut f = file?;
        let md = f.metadata()?;
        let id = super::game::file_id(&md);
        if id != self.id || md.len() < self.at {
            (self.id, self.at) = (id, 0);
            self.rest.clear();
        }
        f.seek(SeekFrom::Start(self.at))?;
        let mut new = Vec::new();
        f.take(READ_AT_ONCE).read_to_end(&mut new)?;
        self.at += new.len() as u64;
        Ok(new)
    }
}

/// What the logs said since the shutdown began.
#[derive(Debug, Default)]
struct Seen {
    began: bool,
    /// How long the game was in its `Shutdown` state, once it left it.
    left: Option<Duration>,
    /// The game logged a failed save.
    failed: bool,
    /// The last destruction step the game began.
    step: Option<String>,
    /// Kiln's last line about a world write: its revision and time, None for a failed one.
    written: Option<Option<(u32, u32)>>,
    /// Kiln wrote the shutdown's own save.
    shutdown_save: bool,
    /// Kiln said that the mods' data was not on disk before a world write.
    data_behind: bool,
}

impl Seen {
    fn game(&mut self, line: &str) {
        let Some((_, text)) = split_game_line(line) else { return };
        if text.starts_with("[app] Trigger gameflow shutdown") {
            (self.began, self.left, self.failed, self.step) = (true, None, false, None);
        }
        if !self.began {
            return;
        }
        if let Some(t) = text.strip_prefix("[game_server] Switching state from Shutdown to ") {
            self.left = t.split_once(" after ").and_then(|(_, d)| game_duration(d)).or(Some(Duration::MAX));
        } else if text.starts_with("[server] Failed to Save") {
            self.failed = true;
        } else if let Some(step) = text.strip_prefix("[app] start destruction step ") {
            self.step = Some(step.trim().to_string());
        }
    }

    /// kiln.log: `[I 09:14:20.195] [service:kiln-saves.dll] saves: ...`. The source comes from Kiln, so a mod's or a
    /// player's text can't pass for it.
    fn kiln(&mut self, line: &str) {
        let Some(text) = line.split_once("] ").and_then(|(_, t)| t.strip_prefix("[service:kiln-saves.dll] saves: ")) else { return };
        if text.starts_with("shutdown begins") {
            // Kiln's log is a file of its own: this can be read before the game's line
            (self.written, self.shutdown_save, self.data_behind) = (None, false, false);
        } else if let Some(t) = text.strip_prefix("world written: revision ") {
            self.written = Some(written(t));
            self.shutdown_save |= t.contains("(shutdown save #");
        } else if text.starts_with("world write #") && text.contains(" FAILED ") {
            self.written = Some(None);
        } else if text.contains("an older generation of mod data") {
            self.data_behind = true;
        }
    }
}

/// `18, world0.ksd, header ok (rev 18, 1798190060), 20.1 ms after ...` -> (18, 1798190060)
fn written(t: &str) -> Option<(u32, u32)> {
    let revision: u32 = t.split_once(',')?.0.parse().ok()?;
    let (rev, rest) = t.split_once("header ok (rev ")?.1.split_once(", ")?;
    (rev.parse::<u32>().ok()? == revision).then_some(())?;
    Some((revision, rest.split_once(')')?.0.parse().ok()?))
}

/// The game's own `128.45 ms`, `693.00 us`, `10.02 s`. None for anything else.
fn game_duration(t: &str) -> Option<Duration> {
    let (n, unit) = t.trim().split_once(' ')?;
    let scale = match unit {
        "ns" => 1e-9,
        "us" => 1e-6,
        "ms" => 1e-3,
        "s" => 1.0,
        _ => return None,
    };
    Duration::try_from_secs_f64(n.parse::<f64>().ok()? * scale).ok()
}

type Mark = Option<(u64, SystemTime)>;

fn mark(p: &Path) -> Mark {
    std::fs::metadata(p).ok().and_then(|m| Some((m.len(), m.modified().ok()?)))
}

/// Follows one server's stop: [`Watch::look`] every second or so.
pub struct Watch {
    save_dir: PathBuf,
    worlds: PathBuf,
    state: PathBuf,
    game: Tail,
    kiln: Tail,
    seen: Seen,
    /// The world file before the shutdown began (Some(None): there was none), and that file's mark. None: not known, the
    /// shutdown had begun before the first look.
    before: Option<Option<Saved>>,
    before_mark: Mark,
    marks: Vec<(PathBuf, Mark)>,
    changed: Instant,
    quiet: Duration,
}

impl Watch {
    /// For a server that runs now: what its logs already say counts.
    pub fn running(server_dir: &Path, save_dir: PathBuf, game_log: PathBuf) -> Self {
        Self::new(server_dir, save_dir, game_log, true)
    }

    /// For a server about to start: the logs of the run before don't count.
    pub fn starting(server_dir: &Path, save_dir: PathBuf, game_log: PathBuf) -> Self {
        Self::new(server_dir, save_dir, game_log, false)
    }

    fn new(server_dir: &Path, save_dir: PathBuf, game_log: PathBuf, from_start: bool) -> Self {
        let mut w = Self {
            worlds: server_dir.join("kiln/data/worlds"),
            state: server_dir.join("kiln/state"),
            game: Tail::new(game_log, from_start),
            kiln: Tail::new(server_dir.join("kiln/logs/kiln.log"), from_start),
            save_dir,
            seen: Seen::default(),
            before: None,
            before_mark: None,
            marks: Vec::new(),
            changed: Instant::now(),
            quiet: quiet(),
        };
        w.look();
        w
    }

    /// Reads what is new.
    pub fn look(&mut self) {
        let Self { game, kiln, seen, .. } = self;
        // taken before the world file is looked at: a stop that begins in between is seen at the next look
        game.each(|l| seen.game(l));
        kiln.each(|l| seen.kiln(l));
        if self.seen.began {
            let marks = self.marks_now();
            if marks != self.marks {
                (self.marks, self.changed) = (marks, Instant::now());
            }
            return;
        }
        let Some(f) = world_file(&self.save_dir) else {
            self.before.get_or_insert(None);
            return;
        };
        let now = mark(&f);
        // (one that is not whole is being written: the one before it stays)
        if now != self.before_mark && let Some(w) = whole_world(&f) {
            (self.before, self.before_mark) = (Some(Some(w)), now);
        }
    }

    fn before(&self) -> Option<&Saved> {
        self.before.as_ref()?.as_ref()
    }

    fn marks_now(&self) -> Vec<(PathBuf, Mark)> {
        let mut v: Vec<PathBuf> = vec![self.game.path.clone(), self.kiln.path.clone()];
        let data = self.before().map(|b| self.worlds.join(&b.world).join("manifests"));
        for d in [Some(self.save_dir.clone()), Some(self.save_dir.join("backup")), Some(self.state.clone()), data].into_iter().flatten() {
            v.extend(std::fs::read_dir(d).into_iter().flatten().flatten().map(|e| e.path()));
        }
        v.sort();
        v.into_iter().map(|p| { let m = mark(&p); (p, m) }).collect()
    }

    /// This stop's save, when it is safely on disk (module docs).
    pub fn proven(&self) -> Option<Saved> {
        let s = &self.seen;
        let left = s.left.filter(|_| s.began)?;
        let w = whole_world(&world_file(&self.save_dir)?)?;
        let ours = match s.written {
            Some(last) => s.shutdown_save && last == Some((w.revision, w.unix)),
            None => {
                left < SAVE_LIMIT
                    && !s.failed
                    && self.before.as_ref().is_some_and(|b| b.as_ref().is_none_or(|b| b.world == w.world && w.revision > b.revision))
            }
        };
        (ours && !s.data_behind && self.mod_data_there(&w)).then_some(w)
    }

    /// Kiln.Saves' manifest of the revision, committed or still pending (a start loads either). Not asked for when the
    /// save before the stop had none.
    fn mod_data_there(&self, w: &Saved) -> bool {
        let dir = self.worlds.join(&w.world).join("manifests");
        let has = |revision: u32| {
            let (committed, pending) = (format!("{revision:010}-"), format!("{revision:010}.pending.json"));
            std::fs::read_dir(&dir).into_iter().flatten().flatten().any(|e| {
                e.file_name().to_str().is_some_and(|n| n == pending || (n.starts_with(&committed) && n.ends_with(".json")))
            })
        };
        !self.before().is_some_and(|b| b.world == w.world && has(b.revision)) || has(w.revision)
    }

    /// The proven save of a game that hangs where nothing is left to write (module docs).
    pub fn nothing_left(&self) -> Option<Saved> {
        if self.seen.step.as_deref() != Some(STEAM_STEP) || self.changed.elapsed() < self.quiet {
            return None;
        }
        self.proven()
    }
}

/// How a wait for a stopping server ended.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum End {
    /// The process ended by itself.
    Itself,
    /// It hangs with its save on disk and nothing left to write: it can be ended now.
    Hung(Saved),
    /// It still runs after the time given to it; the save, when that is proven.
    Late(Option<Saved>),
}

/// Waits up to `timeout` for a server that was asked to stop. Ends nothing itself.
pub fn wait_end(alive: &dyn Fn() -> bool, watch: &mut Watch, timeout: Duration) -> End {
    let began = Instant::now();
    let mut looked = Instant::now();
    while alive() {
        if looked.elapsed() >= Duration::from_secs(1) {
            looked = Instant::now();
            watch.look();
            // (the process may have ended while the files were read)
            if let Some(s) = watch.nothing_left() && alive() {
                return End::Hung(s);
            }
        }
        if began.elapsed() >= timeout {
            watch.look();
            return if alive() { End::Late(watch.proven()) } else { End::Itself };
        }
        std::thread::sleep(Duration::from_millis(100));
    }
    End::Itself
}

/// `<state>/<name>.run.hung-stop.json`: the last run ended this way. Kiln's own note beside the run's log, for `status`,
/// the report and the other one of `kilnctl stop` and `kilnctl run`. So it is written before the game is ended; the next
/// start removes it.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HungStop {
    pub format: u32,
    /// RFC 3339 UTC.
    pub at: String,
    pub save: Saved,
}

impl HungStop {
    pub fn text(&self) -> String {
        format!("{} ({})", self.save.hung_text(), self.at)
    }
}

/// `run_log`: the run's capture file (`<name>.run.log`).
pub fn note_path(run_log: &Path) -> PathBuf {
    run_log.with_extension("hung-stop.json")
}

pub fn write_note(run_log: &Path, save: &Saved) {
    let _ = crate::util::write_json_atomic(&note_path(run_log), &HungStop { format: 1, at: crate::util::now_rfc3339(), save: save.clone() });
}

pub fn clear_note(run_log: &Path) {
    let _ = std::fs::remove_file(note_path(run_log));
}

/// The note, while it still is about the last run: a start Kiln didn't make writes a newer game log.
pub fn read_note(run_log: &Path, game_log: &Path) -> Option<HungStop> {
    let n: HungStop = crate::util::read_json(&note_path(run_log)).ok().flatten()?;
    let at = crate::util::parse_rfc3339(&n.at)?;
    let log = std::fs::metadata(game_log).and_then(|m| m.modified()).ok().and_then(|t| t.duration_since(SystemTime::UNIX_EPOCH).ok());
    log.is_none_or(|t| t.as_secs() as i64 <= at + 5).then_some(n)
}

#[cfg(not(test))]
fn quiet() -> Duration {
    QUIET
}

#[cfg(test)]
thread_local! { pub(crate) static TEST_QUIET: std::cell::Cell<Duration> = const { std::cell::Cell::new(QUIET) }; }

#[cfg(test)]
fn quiet() -> Duration {
    TEST_QUIET.with(|q| q.get())
}

#[cfg(test)]
#[path = "save_proof_tests.rs"]
pub(crate) mod tests;
