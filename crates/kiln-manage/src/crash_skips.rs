//! The mods Kiln's crash guard skips (kiln.start_guard): the game crashed in their start, or their start was cut off twice
//! in a row. The list is `kiln/state/start-guard/<client|server>/skipped.json` in the game folder, written by kiln-core:
//! `{"format":1,"mods":[{"kind","id","name","hash","since","why","file"}],"watched":[...]}`, gone when it would be empty.
//! `why` is `crashed` or `cut-off`. `watched` holds the mods that are started all the same: after a first cut-off, or
//! (`keptBy`) because a world could lose things of the mod without it. The launcher's Play page shows the skipped ones with
//! "Try again" ([`try_again`]), and those a world keeps; the other way to clear an entry is to delete the file, or the entry
//! in it. The file is read again at every start of a mod, so a change counts from the next start of the game.
use crate::error::Result;
use crate::util::io_at;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::path::{Path, PathBuf};

/// The two sides, each with its own list.
pub const SIDES: [&str; 2] = ["client", "server"];

/// The list is a few lines per mod; a file past this is not the guard's.
const MAX_BYTES: u64 = 1 << 20;

/// One skipped mod, or (`kept_by`) one that is started all the same although it would be skipped.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CrashSkip {
    /// `client` or `server`: whose list it is on.
    pub side: String,
    /// kiln | native | dllmod | greeneye | emf | flame | shroudtopia | shroudlink | set
    pub kind: String,
    pub id: String,
    /// The mod's display name, else its id.
    pub name: String,
    /// When the start that never returned was running (as written by the core).
    pub since: String,
    /// `crashed` (Kiln saw the game crash) or `cut-off` (the start was cut off twice, and Kiln saw no crash).
    pub why: String,
    /// Not skipped, because this world could lose these things of it ("3ad85aea: Big Forge").
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kept_by: Option<String>,
}

fn list_path(game: &Path, side: &str) -> PathBuf {
    game.join("kiln").join("state").join("start-guard").join(side).join("skipped.json")
}

/// The file's JSON, or None when there is none, or it is not one of ours to read (a link, too large, not JSON).
fn read(game: &Path, path: &Path) -> Option<Value> {
    crate::engine_mods::refuse_symlink_path(game, path).ok()?;
    let meta = std::fs::metadata(path).ok()?;
    if !meta.is_file() || meta.len() > MAX_BYTES {
        return None;
    }
    serde_json::from_slice(&std::fs::read(path).ok()?).ok()
}

fn text<'a>(entry: &'a Value, key: &str) -> &'a str {
    entry.get(key).and_then(Value::as_str).unwrap_or_default()
}

/// Every skipped mod of the game folder and those a world keeps, the client's first.
pub fn list(game: &Path) -> Vec<CrashSkip> {
    let mut out = Vec::new();
    for side in SIDES {
        let Some(doc) = read(game, &list_path(game, side)) else { continue };
        let entries = |key: &str| doc.get(key).and_then(Value::as_array).cloned().unwrap_or_default();
        let kept = entries("watched").into_iter().filter(|e| !text(e, "keptBy").is_empty());
        for e in entries("mods").into_iter().map(|e| (e, false)).chain(kept.map(|e| (e, true))) {
            let (e, kept) = (&e.0, e.1);
            let (kind, id, name) = (text(e, "kind"), text(e, "id"), text(e, "name"));
            if kind.is_empty() || id.is_empty() {
                continue;
            }
            out.push(CrashSkip {
                side: side.to_string(),
                kind: kind.to_string(),
                id: id.to_string(),
                name: if name.trim().is_empty() { id } else { name }.to_string(),
                since: text(e, "since").to_string(),
                why: if text(e, "why") == "cut-off" { "cut-off" } else { "crashed" }.to_string(),
                kept_by: kept.then(|| text(e, "keptBy").to_string()),
            });
        }
    }
    out
}

/// "Try again": takes one mod off its side's list, so the next start of the game starts it. False when it is not on it.
pub fn try_again(game: &Path, side: &str, kind: &str, id: &str) -> Result<bool> {
    if !SIDES.contains(&side) {
        return Ok(false);
    }
    let path = list_path(game, side);
    crate::engine_mods::refuse_symlink_path(game, &path)?;
    let Some(mut doc) = read(game, &path) else { return Ok(false) };
    let Some(mods) = doc.get_mut("mods").and_then(Value::as_array_mut) else { return Ok(false) };
    let before = mods.len();
    mods.retain(|e| !(text(e, "kind") == kind && text(e, "id") == id));
    if mods.len() == before {
        return Ok(false);
    }
    let empty = mods.is_empty();
    // the mods that are only watched stay in it
    if empty && doc.get("watched").and_then(Value::as_array).is_none_or(Vec::is_empty) {
        std::fs::remove_file(&path).map_err(io_at(&path, "removing"))?;
    } else {
        let bytes = serde_json::to_vec_pretty(&doc)?;
        crate::util::write_atomic(&path, &bytes)?;
    }
    Ok(true)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn game(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("kiln-crash-skips-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn put(game: &Path, side: &str, body: &str) {
        let path = list_path(game, side);
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(path, body).unwrap();
    }

    const TWO: &str = r#"{"format":1,"mods":[
        {"kind":"kiln","id":"a","name":"Mod A","hash":"1","since":"2026-12-25T12:00:00Z"},
        {"kind":"greeneye","id":"b","name":"","hash":"2","since":"2026-12-25T12:00:01Z"}]}"#;

    #[test]
    fn lists_each_side_and_names_a_mod_without_a_name_by_its_id() {
        let g = game("list");
        put(&g, "client", TWO);
        put(&g, "server", r#"{"format":1,"mods":[{"kind":"native","id":"c","name":"C","hash":"3","since":"x"}]}"#);
        let got = list(&g);
        assert_eq!(got.iter().map(|s| (s.side.as_str(), s.id.as_str(), s.name.as_str())).collect::<Vec<_>>(),
                   [("client", "a", "Mod A"), ("client", "b", "b"), ("server", "c", "C")]);
        let _ = std::fs::remove_dir_all(&g);
    }

    #[test]
    fn no_file_and_a_broken_file_list_nothing() {
        let g = game("broken");
        assert!(list(&g).is_empty());
        put(&g, "client", "{not json");
        assert!(list(&g).is_empty());
        assert!(!try_again(&g, "client", "kiln", "a").unwrap());
        // a file that cannot be read is left as it is
        assert_eq!(std::fs::read_to_string(list_path(&g, "client")).unwrap(), "{not json");
        let _ = std::fs::remove_dir_all(&g);
    }

    #[test]
    fn try_again_takes_one_mod_off_one_side_and_removes_an_empty_list() {
        let g = game("again");
        put(&g, "client", TWO);
        put(&g, "server", TWO);
        assert!(!try_again(&g, "client", "native", "a").unwrap(), "the kind is part of the name");
        assert!(!try_again(&g, "elsewhere", "kiln", "a").unwrap());
        assert!(try_again(&g, "client", "kiln", "a").unwrap());
        assert_eq!(list(&g).iter().map(|s| (s.side.as_str(), s.id.as_str())).collect::<Vec<_>>(),
                   [("client", "b"), ("server", "a"), ("server", "b")]);
        // the fields the launcher does not show stay as the core wrote them
        let left: Value = serde_json::from_slice(&std::fs::read(list_path(&g, "client")).unwrap()).unwrap();
        assert_eq!(left["mods"][0]["hash"], "2");
        assert!(try_again(&g, "client", "greeneye", "b").unwrap());
        assert!(!list_path(&g, "client").exists());
        assert_eq!(list(&g).len(), 2);
        let _ = std::fs::remove_dir_all(&g);
    }

    #[test]
    fn says_why_and_which_mods_a_world_keeps_and_leaves_the_watched_ones() {
        let g = game("why");
        put(&g, "client", r#"{"format":1,"mods":[
            {"kind":"kiln","id":"a","name":"A","since":"x","why":"cut-off"},
            {"kind":"kiln","id":"b","name":"B","since":"x","why":"crashed"}],
          "watched":[
            {"kind":"kiln","id":"once","name":"Once","since":"x","why":"cut-off","mark":"1-2-3"},
            {"kind":"kiln","id":"forge","name":"Forge","since":"x","why":"crashed","keptBy":"3ad85aea: Big Forge"}]}"#);
        let got = list(&g);
        assert_eq!(got.iter().map(|s| (s.id.as_str(), s.why.as_str(), s.kept_by.as_deref())).collect::<Vec<_>>(),
                   [("a", "cut-off", None), ("b", "crashed", None), ("forge", "crashed", Some("3ad85aea: Big Forge"))],
                   "a mod that was cut off once is started again: nothing to show");
        assert!(!try_again(&g, "client", "kiln", "forge").unwrap(), "it is not skipped");
        assert!(try_again(&g, "client", "kiln", "a").unwrap());
        assert!(try_again(&g, "client", "kiln", "b").unwrap());
        let left: Value = serde_json::from_slice(&std::fs::read(list_path(&g, "client")).unwrap()).unwrap();
        assert_eq!(left["watched"].as_array().unwrap().len(), 2, "what the core watches stays written down");
        assert_eq!(list(&g).len(), 1);
        let _ = std::fs::remove_dir_all(&g);
    }
}
