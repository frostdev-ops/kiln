//! One cook asked for (Play's, "Cook again") runs at a time for each game in this program. One asked for while another
//! runs does not fail on the game's lock ([`crate::state::lock_game`]): it waits its turn, hears what the running one
//! says, gets what it cooked, and then cooks only what is left (docs/kiln/launcher/app.md "Cooking mods"). The
//! background cook needs no turn: it gives way ([`crate::give_way`]) and Play joins it ([`crate::cook_ahead`]).
//!
//! Another program that holds the game's lock (kilnctl, `kiln cook`, a second launcher) has no turn to wait for:
//! [`past_busy`] tries again until the lock is free.

use crate::cook::{CookJob, ModCook};
use crate::{Error, ErrorCode, Result};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::mpsc::{RecvTimeoutError, Sender, channel};
use std::sync::{LazyLock, Mutex, MutexGuard};
use std::time::{Duration, Instant};

/// The `detail.kind` of a cook canceled while it waited for another: the window ends the start it belonged to
/// (launcher/src/shell/cook.ts).
pub const WAITING_KIND: &str = "waiting_for_cook";

/// One thing the running cook said, as its own progress shows it.
#[derive(Debug, Clone)]
pub struct Step {
    pub active: usize,
    pub done: usize,
    pub total: usize,
    pub failed: usize,
    pub job: CookJob,
    pub line: Option<String>,
    pub ended: bool,
}

/// Who asks for a turn.
pub enum For<'a> {
    /// A start of the game (Play's cook): next in line.
    Start,
    /// "Cook again": after every waiting start, and not while `start_coming()` says a start is between its cook and its
    /// game (it takes the game's lock next).
    Asked { start_coming: &'a dyn Fn() -> bool },
}

/// How often a waiting cook looks whether it was canceled, or whether its turn came.
const LOOK: Duration = Duration::from_millis(100);

enum Msg {
    Step(Step),
    Cooked(Vec<(ModCook, String)>),
}

/// The cooks of one game in this program.
#[derive(Default)]
struct Game {
    held: bool,
    /// Starts that wait: a "Cook again" lets them go first.
    starts: usize,
    waiting: Vec<Sender<Msg>>,
    /// What the running cook said last, for whoever comes in between two lines.
    last: Option<Step>,
}

static GAMES: LazyLock<Mutex<HashMap<PathBuf, Game>>> = LazyLock::new(Default::default);

fn games() -> MutexGuard<'static, HashMap<PathBuf, Game>> {
    GAMES.lock().unwrap_or_else(|e| e.into_inner())
}

/// The turn of one game's cook, held until [`Turn::finish`] or dropped.
pub struct Turn {
    game: PathBuf,
    before: Vec<(ModCook, String)>,
    /// The identity each mod was due with, from the steps this cook said.
    identities: Mutex<HashMap<String, String>>,
    released: bool,
}

fn canceled_waiting() -> Error {
    Error::new(ErrorCode::Canceled, "canceled").with_detail(serde_json::json!({ "kind": WAITING_KIND }))
}

/// Takes the turn of the cook of the game in `game_dir`: at once when no other runs, else after it. Meanwhile `heard`
/// gets what the running one says (None: there is a wait, and nothing to show of it yet). `canceled` ends the wait
/// (`Canceled`, [`WAITING_KIND`]); the cook that runs goes on.
pub fn take(game_dir: &Path, who: For<'_>, heard: &mut dyn FnMut(Option<&Step>), canceled: &dyn Fn() -> bool) -> Result<Turn> {
    let game = crate::util::lasting_path(game_dir);
    let start = matches!(who, For::Start);
    let mut turn = Turn { game: game.clone(), before: Vec::new(), identities: Default::default(), released: true };
    // dropped after `all` below: it takes the same lock
    let mut in_line: Option<InLine> = None;
    let mut said = false;
    loop {
        let held_back = match &who {
            For::Start => false,
            For::Asked { start_coming } => start_coming(),
        };
        let running = {
            let mut all = games();
            let g = all.entry(game.clone()).or_default();
            if !g.held && !held_back && (start || g.starts == 0) {
                g.held = true;
                turn.released = false;
                return Ok(turn);
            }
            if start && in_line.is_none() {
                g.starts += 1;
                in_line = Some(InLine(game.clone()));
            }
            g.held.then(|| {
                let (tx, rx) = channel();
                if let Some(s) = &g.last {
                    let _ = tx.send(Msg::Step(s.clone()));
                }
                g.waiting.push(tx);
                rx
            })
        };
        if !said {
            heard(None);
            said = true;
        }
        match running {
            // hear the one that runs until it ends
            Some(rx) => loop {
                match rx.recv_timeout(LOOK) {
                    Ok(Msg::Step(s)) => heard(Some(&s)),
                    Ok(Msg::Cooked(c)) => turn.joined(&c),
                    Err(RecvTimeoutError::Timeout) => {}
                    Err(RecvTimeoutError::Disconnected) => break,
                }
                if canceled() {
                    break;
                }
            },
            None => std::thread::sleep(LOOK),
        }
        if canceled() {
            return Err(canceled_waiting());
        }
    }
}

/// A start counted in [`Game::starts`] until it has the turn or gives up, however it ends (a panic in `heard` too:
/// "Cook again" would wait for it for ever).
struct InLine(PathBuf);

impl Drop for InLine {
    fn drop(&mut self) {
        if let Some(g) = games().get_mut(&self.0) {
            g.starts = g.starts.saturating_sub(1);
        }
    }
}

impl Turn {
    /// What the cooks this one waited for cooked, and what was added by [`Turn::joined`], each with the identity it was
    /// due with ([`crate::cook::cook_due_after_events`]'s `before`).
    pub fn before(&self) -> &[(ModCook, String)] {
        &self.before
    }

    /// Adds what a cook this one waited for, or a background cook it joined, cooked. The later word on a mod counts.
    pub fn joined(&mut self, cooked: &[(ModCook, String)]) {
        for (m, identity) in cooked {
            self.before.retain(|(b, _)| b.id != m.id);
            self.before.push((m.clone(), identity.clone()));
        }
    }

    /// Passes what this cook says to whoever waits.
    pub fn said(&self, step: Step) {
        self.identities.lock().unwrap_or_else(|e| e.into_inner()).insert(step.job.id.clone(), step.job.identity.clone());
        if let Some(g) = games().get_mut(&self.game) {
            g.waiting.retain(|tx| tx.send(Msg::Step(step.clone())).is_ok());
            g.last = Some(step);
        }
    }

    /// "Cook again" of a mod the cook this one waited for has just cooked: its result, as long as the mod is still the
    /// one that was cooked (`jobs`: the plan now). None: cook it.
    pub fn just_cooked(&self, id: &str, jobs: &[CookJob]) -> Option<ModCook> {
        let (m, identity) = self.before.iter().find(|(m, _)| m.id == id)?;
        jobs.iter().any(|j| j.id == id && j.identity == *identity).then(|| m.clone())
    }

    /// The cook is done: whoever waits gets what it cooked (`mods`, the run's result), and the turn is free.
    pub fn finish(mut self, mods: &[ModCook]) {
        let cooked: Vec<(ModCook, String)> = {
            let said = self.identities.lock().unwrap_or_else(|e| e.into_inner());
            mods.iter()
                .filter_map(|m| {
                    let identity = said.get(&m.id).or_else(|| self.before.iter().find(|(b, _)| b.id == m.id).map(|(_, i)| i))?;
                    Some((m.clone(), identity.clone()))
                })
                .collect()
        };
        self.release(Some(cooked));
    }

    fn release(&mut self, cooked: Option<Vec<(ModCook, String)>>) {
        if std::mem::replace(&mut self.released, true) {
            return;
        }
        let mut all = games();
        let Some(g) = all.get_mut(&self.game) else { return };
        if let Some(cooked) = cooked {
            for tx in &g.waiting {
                let _ = tx.send(Msg::Cooked(cooked.clone()));
            }
        }
        g.held = false;
        g.last = None;
        g.waiting.clear();
        if g.starts == 0 {
            all.remove(&self.game);
        }
    }
}

impl Drop for Turn {
    fn drop(&mut self) {
        self.release(None);
    }
}

/// The longest pause between two tries of [`past_busy`].
const TRY_AGAIN_MAX: Duration = Duration::from_secs(1);

/// Runs `cook` until it no longer finds the game's lock, or what else it needs, held by another program: a cook asked
/// for is never answered with `busy`. `waiting` is called after each refusal; `canceled` ends the wait
/// ([`WAITING_KIND`]). A Cancel once the cook itself `began` is the cook's own: its error stays as it is.
pub fn past_busy<T>(cook: &mut dyn FnMut() -> Result<T>, waiting: &mut dyn FnMut(), began: &dyn Fn() -> bool, canceled: &dyn Fn() -> bool) -> Result<T> {
    let mut waited = false;
    let mut pause = LOOK;
    loop {
        match cook() {
            Err(e) if e.code == ErrorCode::Busy => {
                waiting();
                waited = true;
                let until = Instant::now() + pause;
                pause = (pause * 2).min(TRY_AGAIN_MAX);
                loop {
                    if canceled() {
                        return Err(canceled_waiting());
                    }
                    let left = until.saturating_duration_since(Instant::now());
                    if left.is_zero() {
                        break;
                    }
                    std::thread::sleep(left.min(LOOK));
                }
            }
            // canceled inside the lock's own wait, after a refusal: a wait that was canceled all the same
            Err(e) if waited && e.code == ErrorCode::Canceled && !began() => return Err(canceled_waiting()),
            other => return other,
        }
    }
}

/// Waits until no other program holds the lock of the game in `game_dir` ([`crate::state::lock_game`]), as
/// [`past_busy`] does: `waiting` is told at once, not after the lock's own wait of ten seconds. A background cook of the
/// game is asked to stop, so Play joins it first.
pub fn free(game_dir: &Path, waiting: &mut dyn FnMut(), canceled: &dyn Fn() -> bool) -> Result<()> {
    past_busy(&mut || crate::state::lock_game(game_dir, Duration::ZERO, &|| false).map(drop), waiting, &|| false, canceled)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::cook::CookReason;
    use std::sync::atomic::{AtomicBool, Ordering};

    /// Long enough for a thread that may go on to have gone on.
    const SOON: Duration = Duration::from_millis(400);
    const AT_LAST: Duration = Duration::from_secs(20);

    fn job(id: &str, identity: &str) -> CookJob {
        CookJob { id: id.into(), name: id.to_uppercase(), folder: PathBuf::from(id), package: None, identity: identity.into(), kiln: None,
                  reason: Some(CookReason::NotCooked), last: None }
    }

    fn cooked(id: &str, ok: bool) -> ModCook {
        ModCook { id: id.into(), name: id.to_uppercase(), reason: CookReason::NotCooked, ok, error: (!ok).then(|| "boom".into()) }
    }

    fn step(id: &str, identity: &str, line: &str) -> Step {
        Step { active: 1, done: 0, total: 2, failed: 0, job: job(id, identity), line: Some(line.into()), ended: false }
    }

    fn game(name: &str) -> PathBuf {
        std::env::temp_dir().join(format!("kiln-cook-turn-{name}-{}", std::process::id()))
    }

    const NEVER: &dyn Fn() -> bool = &|| false;

    /// A cook asked for in a thread of its own: its turn's `before` and the lines it heard arrive once it has the turn,
    /// which it then holds until `done` is dropped.
    struct Second {
        got: std::sync::mpsc::Receiver<(Vec<(String, bool, String)>, Vec<String>)>,
        done: std::sync::mpsc::Sender<()>,
        thread: std::thread::JoinHandle<()>,
    }

    fn second(dir: &Path, start: bool, coming: std::sync::Arc<AtomicBool>) -> Second {
        let (got_tx, got) = channel();
        let (done, done_rx) = channel::<()>();
        let dir = dir.to_owned();
        let thread = std::thread::spawn(move || {
            let mut lines = Vec::new();
            let start_coming = || coming.load(Ordering::SeqCst);
            let who = if start { For::Start } else { For::Asked { start_coming: &start_coming } };
            let turn = take(&dir, who, &mut |s| lines.extend(s.and_then(|s| s.line.clone())), NEVER).unwrap();
            let before = turn.before().iter().map(|(m, identity)| (m.id.clone(), m.ok, identity.clone())).collect();
            got_tx.send((before, lines)).unwrap();
            let _ = done_rx.recv_timeout(AT_LAST);
        });
        Second { got, done, thread }
    }

    fn nobody() -> std::sync::Arc<AtomicBool> {
        Default::default()
    }

    #[test]
    fn a_second_cook_waits_for_the_first_hears_it_and_gets_what_it_cooked() {
        let dir = game("second");
        let first = take(&dir, For::Start, &mut |_| {}, NEVER).unwrap();
        first.said(step("a", "i1", "a: before the second came"));
        let play = second(&dir, true, nobody());
        assert_eq!(play.got.recv_timeout(SOON).err(), Some(RecvTimeoutError::Timeout), "it must wait");
        first.said(step("b", "i2", "b: while the second waits"));
        first.finish(&[cooked("a", true), cooked("b", false)]);
        let (before, lines) = play.got.recv_timeout(AT_LAST).unwrap();
        assert_eq!(before, [("a".to_string(), true, "i1".to_string()), ("b".to_string(), false, "i2".to_string())]);
        // what the running one said last is shown at once, then everything it says
        assert_eq!(lines, ["a: before the second came", "b: while the second waits"]);
        drop(play.done);
        play.thread.join().unwrap();
    }

    #[test]
    fn what_a_joined_background_cook_cooked_reaches_whoever_waits() {
        let dir = game("joined");
        let mut first = take(&dir, For::Start, &mut |_| {}, NEVER).unwrap();
        first.joined(&[(cooked("a", true), "i1".into())]);
        assert_eq!(first.before().len(), 1);
        let play = second(&dir, true, nobody());
        assert_eq!(play.got.recv_timeout(SOON).err(), Some(RecvTimeoutError::Timeout), "it must wait");
        first.finish(&[cooked("a", true)]);
        assert_eq!(play.got.recv_timeout(AT_LAST).unwrap().0, [("a".to_string(), true, "i1".to_string())]);
        drop(play.done);
        play.thread.join().unwrap();
    }

    #[test]
    fn a_stopped_cook_leaves_the_next_to_cook_everything() {
        let dir = game("stopped");
        let first = take(&dir, For::Start, &mut |_| {}, NEVER).unwrap();
        first.said(step("a", "i1", "a: cooking"));
        let play = second(&dir, true, nobody());
        assert_eq!(play.got.recv_timeout(SOON).err(), Some(RecvTimeoutError::Timeout), "it must wait");
        drop(first); // canceled, or failed as a whole
        assert_eq!(play.got.recv_timeout(AT_LAST).unwrap().0, []);
        drop(play.done);
        play.thread.join().unwrap();
    }

    #[test]
    fn a_canceled_wait_ends_and_the_running_cook_goes_on() {
        let dir = game("canceled");
        let first = take(&dir, For::Start, &mut |_| {}, NEVER).unwrap();
        let (mut waited, stop) = (false, AtomicBool::new(false));
        let e = take(&dir, For::Start, &mut |_| {
            waited = true;
            stop.store(true, Ordering::SeqCst);
        }, &|| stop.load(Ordering::SeqCst)).err().expect("canceled");
        assert!(waited);
        assert_eq!(e.code, ErrorCode::Canceled);
        assert_eq!(e.detail.unwrap()["kind"], WAITING_KIND);
        // the first still holds the turn, and a canceled start no longer goes before a "Cook again"
        let again = second(&dir, false, nobody());
        assert_eq!(again.got.recv_timeout(SOON).err(), Some(RecvTimeoutError::Timeout), "it must wait");
        first.finish(&[]);
        again.got.recv_timeout(AT_LAST).unwrap();
        drop(again.done);
        again.thread.join().unwrap();
    }

    #[test]
    fn a_start_goes_before_a_cook_again() {
        let dir = game("order");
        let first = take(&dir, For::Start, &mut |_| {}, NEVER).unwrap();
        let again = second(&dir, false, nobody());
        std::thread::sleep(SOON);
        let play = second(&dir, true, nobody());
        std::thread::sleep(SOON);
        first.finish(&[]);
        play.got.recv_timeout(AT_LAST).unwrap();
        assert_eq!(again.got.recv_timeout(SOON).err(), Some(RecvTimeoutError::Timeout), "the start's turn");
        drop(play.done);
        play.thread.join().unwrap();
        again.got.recv_timeout(AT_LAST).unwrap();
        drop(again.done);
        again.thread.join().unwrap();
    }

    #[test]
    fn cook_again_waits_while_a_start_is_on_its_way_to_the_game() {
        let dir = game("coming");
        let coming = std::sync::Arc::new(AtomicBool::new(true));
        let again = second(&dir, false, coming.clone());
        assert_eq!(again.got.recv_timeout(SOON).err(), Some(RecvTimeoutError::Timeout), "it must wait");
        coming.store(false, Ordering::SeqCst);
        again.got.recv_timeout(AT_LAST).unwrap();
        drop(again.done);
        again.thread.join().unwrap();
    }

    #[test]
    fn a_mod_just_cooked_by_the_cook_waited_for_is_not_cooked_again() {
        let dir = game("just");
        let mut turn = take(&dir, For::Start, &mut |_| {}, NEVER).unwrap();
        turn.joined(&[(cooked("a", true), "i1".into())]);
        assert_eq!(turn.just_cooked("a", &[job("a", "i1")]), Some(cooked("a", true)));
        assert_eq!(turn.just_cooked("a", &[job("a", "updated since")]), None);
        assert_eq!(turn.just_cooked("b", &[job("b", "i2")]), None);
    }

    #[test]
    fn another_programs_cook_is_waited_for_not_answered_with_busy() {
        let dir = game("busy");
        std::fs::create_dir_all(dir.join(crate::paths::game::KILN)).unwrap();
        let held = crate::state::lock_game(&dir, Duration::ZERO, NEVER).unwrap().unwrap();
        let other = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(600));
            drop(held);
        });
        let mut waits = 0;
        let got = past_busy(&mut || crate::state::lock_game(&dir, Duration::from_millis(100), NEVER).map(|l| l.is_some()), &mut || waits += 1, NEVER, NEVER);
        other.join().unwrap();
        assert!(got.unwrap());
        assert!(waits > 0);

        let _held = crate::state::lock_game(&dir, Duration::ZERO, NEVER).unwrap().unwrap();
        let stop = AtomicBool::new(false);
        let e = past_busy(&mut || crate::state::lock_game(&dir, Duration::from_millis(50), NEVER).map(|_| ()),
                          &mut || stop.store(true, Ordering::SeqCst), NEVER, &|| stop.load(Ordering::SeqCst)).unwrap_err();
        assert_eq!(e.code, ErrorCode::Canceled);
        assert_eq!(e.detail.unwrap()["kind"], WAITING_KIND);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// The wait is said at once (the lock's own wait is ten seconds long), and a Cancel in it is one of the wait.
    #[test]
    fn a_game_another_program_holds_is_waited_for_and_said_at_once() {
        let dir = game("free");
        std::fs::create_dir_all(dir.join(crate::paths::game::KILN)).unwrap();
        let held = crate::state::lock_game(&dir, Duration::ZERO, NEVER).unwrap().unwrap();
        let (stop, asked) = (AtomicBool::new(false), Instant::now());
        let e = free(&dir, &mut || stop.store(true, Ordering::SeqCst), &|| stop.load(Ordering::SeqCst)).expect_err("held");
        assert!(asked.elapsed() < Duration::from_secs(3), "{:?}", asked.elapsed());
        assert_eq!((e.code, e.detail.unwrap()["kind"].clone()), (ErrorCode::Canceled, WAITING_KIND.into()));
        let other = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(600));
            drop(held);
        });
        let mut waits = 0;
        free(&dir, &mut || waits += 1, NEVER).unwrap();
        assert!(waits > 0);
        other.join().unwrap();
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// A Cancel of the cook itself, after it had waited for the lock, is that cook's: the start goes on without it.
    #[test]
    fn a_cancel_of_a_cook_that_had_waited_is_no_canceled_wait() {
        for (began, kind) in [(true, None), (false, Some(WAITING_KIND))] {
            let mut tries = 0;
            let e = past_busy::<()>(&mut || {
                tries += 1;
                Err(Error::new(if tries == 1 { ErrorCode::Busy } else { ErrorCode::Canceled }, "x"))
            }, &mut || {}, &|| began, NEVER).unwrap_err();
            assert_eq!(e.code, ErrorCode::Canceled);
            assert_eq!(e.detail.as_ref().and_then(|d| d["kind"].as_str()), kind, "began: {began}");
        }
    }

    /// A start whose progress panicked while it waited is no longer in line: "Cook again" does not wait for it for ever.
    #[test]
    fn a_start_that_panicked_in_its_wait_is_out_of_the_line() {
        let dir = game("panicked");
        let first = take(&dir, For::Start, &mut |_| {}, NEVER).unwrap();
        let panicked = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            let _ = take(&dir, For::Start, &mut |_| panic!("a bug in the progress"), NEVER);
        }));
        assert!(panicked.is_err());
        first.finish(&[]);
        let again = second(&dir, false, nobody());
        again.got.recv_timeout(Duration::from_secs(3)).expect("nobody is before it");
        drop(again.done);
        again.thread.join().unwrap();
    }
}
