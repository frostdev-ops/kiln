//! The game converts saves of its old format and moves the old files into a `migrated` folder beside the new ones
//! (`savedata2-migration`); it never reads them back. They are no save slots, and every backup, restore, profile switch
//! and transfer keeps every one of them.

use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::paths::DataDirs;
use kiln_manage::saves::archive;
use kiln_manage::saves::profile_saves::{self, SaveOwner, SeedMode};
use kiln_manage::saves::{self, BackupReason, SaveDir};
use kiln_manage::{ErrorCode, hash, profile};
use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};

struct Fx {
    root: PathBuf,
    dirs: DataDirs,
    inst: GameInstall,
    /// `Saved Games/keen games/Enshrouded`
    local: PathBuf,
    saves: Vec<SaveDir>,
}

impl Drop for Fx {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.root);
    }
}

/// The files the game moved away, as a player's game folder has them: beside the new saves in `default`, and one folder
/// written `Migrated` next to it (Windows does not tell the case apart).
const OLD: &[(&str, &str)] = &[
    ("default/migrated/3ad85aea", "old world one"),
    ("default/migrated/3ad85aea-1", "old world one, older"),
    ("default/migrated/3ad85aea-index", "{\"latest\":0}"),
    ("default/migrated/3ad85aea_info", "old world one, info"),
    ("default/migrated/3bd85c7d", "old world two"),
    ("default/migrated/characters", "old characters"),
    ("default/migrated/characters-index", "{\"latest\":0}"),
    ("Migrated/38d857c4", "old world three"),
];

const LIVE: &[(&str, &str)] = &[
    ("local_settings.json", "{}"),
    ("default/world1.ksd", "new world"),
    ("default/character0.ksd", "new character"),
];

fn put(path: &Path, bytes: &[u8]) {
    fs::create_dir_all(path.parent().unwrap()).unwrap();
    fs::write(path, bytes).unwrap();
}

fn fixture(name: &str) -> Fx {
    let root = std::env::temp_dir().join(format!("kiln-old-copies-{name}-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    let dirs = DataDirs::at(root.join("data"));
    let game = root.join("game");
    put(&game.join("enshrouded.exe"), b"MZ");
    fs::create_dir_all(game.join("kiln")).unwrap();
    let local = root.join("Saved Games/keen games/Enshrouded");
    for (rel, bytes) in LIVE.iter().chain(OLD) {
        put(&local.join(rel), bytes.as_bytes());
    }
    let inst = GameInstall {
        id: format!("old-{name}"),
        kind: GameKind::Client,
        path: game,
        exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID,
        library: None,
        platform: Platform::Proton,
        prefix: None,
        build_id: None,
        exe_sha256: None,
        steam_flavor: None,
        path_mode: PathMode::Copy,
        source: "manual".into(),
    };
    let saves = vec![SaveDir { label: "local".into(), path: local.clone(), steam_id: None, recursive: true }];
    Fx { root, dirs, inst, local, saves }
}

/// Every file under `dir`, '/' separated, with its content.
fn tree(dir: &Path) -> BTreeMap<String, Vec<u8>> {
    fn walk(dir: &Path, prefix: &str, out: &mut BTreeMap<String, Vec<u8>>) {
        let Ok(rd) = fs::read_dir(dir) else { return };
        for e in rd {
            let e = e.unwrap();
            let rel = format!("{prefix}{}", e.file_name().to_string_lossy());
            if e.file_type().unwrap().is_dir() {
                walk(&e.path(), &format!("{rel}/"), out);
            } else {
                out.insert(rel, fs::read(e.path()).unwrap());
            }
        }
    }
    let mut out = BTreeMap::new();
    walk(dir, "", &mut out);
    out
}

fn old_of(t: &BTreeMap<String, Vec<u8>>) -> Vec<(&str, &[u8])> {
    t.iter().filter(|(rel, _)| rel.to_ascii_lowercase().contains("migrated/")).map(|(r, b)| (r.as_str(), b.as_slice())).collect()
}

#[test]
fn old_copies_are_no_save_slots() {
    let fx = fixture("slots");
    let slots = archive::list_slots_in(&fx.inst, &fx.saves).unwrap();
    let got: Vec<(&str, &str)> = slots.iter().map(|s| (s.subdir.as_str(), s.slot_key.as_str())).collect();
    assert_eq!(got, [("default", "world1"), ("default", "character0")], "{slots:#?}");
    let files: Vec<String> = saves::list_in(&fx.saves).unwrap().into_iter().map(|s| s.file).collect();
    assert_eq!(files, ["character0.ksd", "world1.ksd", "local_settings.json"]);

    // what the Saves page says instead: where they are and how many saves of the old format each folder holds
    let old = archive::old_copies_in(&fx.saves).unwrap();
    let got: Vec<(PathBuf, u32)> = old.iter().map(|o| (PathBuf::from(&o.folder), o.count)).collect();
    assert_eq!(got, [(fx.local.join("Migrated"), 1), (fx.local.join("default/migrated"), 3)]);
}

#[test]
fn an_old_copy_is_never_archived_or_freed_as_a_slot() {
    let fx = fixture("archive");
    let before = tree(&fx.local);
    for rel in ["default/migrated/3ad85aea", "default/migrated/characters", "Migrated/38d857c4"] {
        let path = fx.local.join(rel);
        let err = archive::archive_slot_in(&fx.dirs, &fx.inst, &fx.saves, path.to_str().unwrap(), "old", None, true, &|| Ok(false))
            .unwrap_err();
        assert_eq!(err.code, ErrorCode::NotFound, "{rel}: {err}");
    }
    assert_eq!(tree(&fx.local), before);
}

#[test]
fn every_backup_holds_the_old_copies_and_a_restore_brings_them_back() {
    let fx = fixture("backup");
    let before = tree(&fx.local);
    let b = saves::backup_from(&fx.dirs, &fx.inst, &fx.saves, BackupReason::Manual, None, None).unwrap();
    assert_eq!(b.files as usize, LIVE.len() + OLD.len());
    fs::remove_dir_all(&fx.local).unwrap();
    fs::create_dir_all(&fx.local).unwrap();
    saves::restore_to(&fx.dirs, &fx.inst, &fx.saves, &b.id).unwrap();
    assert_eq!(tree(&fx.local), before);
}

/// The first old world as a launcher before 0.2.0-dev.33.33 archived and freed it, listed as a world slot: all four of
/// its files.
const ARCHIVED: &[(&str, &str)] = &[
    ("default/migrated/3ad85aea", "old world one"),
    ("default/migrated/3ad85aea-1", "old world one, older"),
    ("default/migrated/3ad85aea-index", "{\"latest\":0}"),
    ("default/migrated/3ad85aea_info", "old world one, info"),
];

/// Writes that archive as the earlier launcher did: the manifest has no word of old copies.
fn earlier_archive(fx: &Fx, id: &str) {
    write_archive(fx, id, "world", "legacy-hex", "3ad85aea", ARCHIVED, &[]);
}

/// `records`: Kiln's records (`label/file`) as they were when the archive was made.
fn write_archive(fx: &Fx, id: &str, kind: &str, format: &str, slot: &str, files: &[(&str, &str)], records: &[(&str, &str)]) {
    write_archive_with_world_files(fx, id, kind, format, slot, files, records, None);
}

/// [`write_archive`], with the `worldFiles` list (`label/file`) a 1.0 launcher writes beside the entries.
#[allow(clippy::too_many_arguments)]
fn write_archive_with_world_files(fx: &Fx, id: &str, kind: &str, format: &str, slot: &str, files: &[(&str, &str)],
    records: &[(&str, &str)], world_files: Option<&[(&str, &str)]>) {
    let dir = archive::archives_root(&fx.dirs, &fx.inst).join(id);
    let (mut entries, mut rows, mut total) = (Vec::new(), Vec::new(), 0);
    let slot_files = files.iter().map(|(rel, text)| ("slot", "local", *rel, *text));
    let records = records.iter().map(|(path, text)| {
        let (label, rel) = path.split_once('/').unwrap();
        (label, label, rel, *text)
    });
    for (role, label, rel, text) in slot_files.chain(records) {
        put(&dir.join(label).join(rel), text.as_bytes());
        let (size, sha) = (text.len(), hash::sha256_hex(text.as_bytes()));
        rows.push((role, label, rel, size, sha.clone()));
        entries.push(serde_json::json!({ "role": role, "dir": label, "rel": rel, "source": "x", "size": size, "sha256": sha }));
        total += size;
    }
    rows.sort();
    let rows: String = rows.iter().map(|(role, dir, rel, size, sha)| format!("{role}|{dir}|{rel}|{size}|{sha}\n")).collect();
    let manifest = serde_json::json!({
        "format": 1, "id": id, "gameId": fx.inst.id, "name": "World slot 1", "kind": kind, "slotFormat": format,
        "originalSlot": slot, "sourceDirLabel": "local", "sourceSubdir": "default/migrated",
        "created": "2026-12-21T20:30:34Z", "freedSlot": true, "hasKilnData": false, "files": entries.len(), "bytes": total,
        "manifestSha256": hash::sha256_hex(rows.as_bytes()),
        "entries": entries,
    });
    let mut manifest = manifest;
    if let Some(world_files) = world_files {
        let (mut entries, mut rows) = (Vec::new(), Vec::new());
        for (path, text) in world_files {
            let (label, rel) = path.split_once('/').unwrap();
            put(&dir.join(label).join(rel), text.as_bytes());
            let (size, sha) = (text.len(), hash::sha256_hex(text.as_bytes()));
            rows.push((label, label, rel, size, sha.clone()));
            entries.push(serde_json::json!({ "role": label, "dir": label, "rel": rel, "source": "x", "size": size, "sha256": sha }));
        }
        rows.sort();
        let rows: String = rows.iter().map(|(role, dir, rel, size, sha)| format!("{role}|{dir}|{rel}|{size}|{sha}\n")).collect();
        manifest["worldFiles"] = serde_json::Value::Array(entries);
        manifest["worldFilesSha256"] = serde_json::Value::String(hash::sha256_hex(rows.as_bytes()));
    }
    fs::write(dir.join("archive.json"), serde_json::to_vec_pretty(&manifest).unwrap()).unwrap();
}

/// Kiln's world files (1.0) are records of today's worlds too. An old copy is no world: neither its archive nor a backup
/// that holds it brings any back or sets one aside.
#[test]
fn an_old_copy_claims_no_world_files() {
    let fx = fixture("world-files");
    let spawn = fx.inst.path.join("kiln/data/spawn/3ad85aea.json");
    put(&spawn, b"today");
    write_archive_with_world_files(&fx, "world", "world", "legacy-hex", "3ad85aea", ARCHIVED, &[],
        Some(&[("kiln-spawn/3ad85aea.json", "three days ago")]));
    for (rel, _) in ARCHIVED {
        fs::remove_file(fx.local.join(rel)).unwrap();
    }
    let done = archive::restore_archive_in(&fx.dirs, &fx.inst, &fx.saves, "world", None, true, &|| Ok(false)).unwrap();
    assert!(done.world_files_aside.is_empty() && !done.world_files_omitted, "{done:?}");
    assert_eq!(fs::read(&spawn).unwrap(), b"today");

    // a backup made while the world had no such file yet leaves the one there now where it is
    fs::remove_file(&spawn).unwrap();
    let b = saves::backup_from(&fx.dirs, &fx.inst, &fx.saves, BackupReason::Manual, None, None).unwrap();
    put(&spawn, b"later");
    saves::restore_to(&fx.dirs, &fx.inst, &fx.saves, &b.id).unwrap();
    assert_eq!(fs::read(&spawn).unwrap(), b"later");
}

#[test]
fn an_earlier_archive_of_an_old_copy_goes_back_into_migrated_only() {
    let fx = fixture("earlier");
    let before = tree(&fx.local);
    // freeing the "slot" took the four files out of the folder
    for (rel, _) in ARCHIVED {
        fs::remove_file(fx.local.join(rel)).unwrap();
    }
    let id = "20261221T203034Z-world-slot-1";
    earlier_archive(&fx, id);
    let listed = archive::list_archives(&fx.dirs, &fx.inst).unwrap();
    assert!(listed[0].from_old_copies, "{listed:#?}");

    // one place only: where it came from, never one of the game's ten slots
    let opts = archive::slot_options_in(&fx.dirs, &fx.inst, &fx.saves, id).unwrap();
    let got: Vec<(&str, bool, bool)> = opts.iter().map(|o| (o.slot_key.as_str(), o.occupied, o.recommended)).collect();
    assert_eq!(got, [("3ad85aea", false, true)]);
    let restore = |slot: Option<&str>, overwrite: bool| {
        archive::restore_archive_in(&fx.dirs, &fx.inst, &fx.saves, id, slot, overwrite, &|| Ok(false))
    };
    let err = restore(Some("3bd85c7d"), true).unwrap_err();
    assert_eq!(err.code, ErrorCode::InvalidArgument, "{err}");

    assert_eq!(restore(None, false).unwrap().restored_slot, "3ad85aea");
    assert_eq!(tree(&fx.local), before, "back in `migrated`, and nothing else changed");

    // there again, the very same files: nothing to do. A file of its own beside them is no reason to refuse.
    put(&fx.local.join("default/migrated/3ad85aea-2"), b"a later rolling file");
    let mut want = before;
    want.insert("default/migrated/3ad85aea-2".into(), b"a later rolling file".to_vec());
    assert!(!archive::slot_options_in(&fx.dirs, &fx.inst, &fx.saves, id).unwrap()[0].occupied);
    restore(None, false).unwrap();
    assert_eq!(tree(&fx.local), want);

    // another old copy under one of its names is never written over, confirmed or not: the archive keeps this one
    put(&fx.local.join("default/migrated/3ad85aea-1"), b"another world's");
    fs::remove_file(fx.local.join("default/migrated/3ad85aea")).unwrap();
    want.insert("default/migrated/3ad85aea-1".into(), b"another world's".to_vec());
    want.remove("default/migrated/3ad85aea");
    let opts = archive::slot_options_in(&fx.dirs, &fx.inst, &fx.saves, id).unwrap();
    assert_eq!((opts[0].occupied, opts[0].existing_file.as_deref()), (true, Some("3ad85aea-1")));
    for overwrite in [false, true] {
        let err = restore(None, overwrite).unwrap_err();
        assert_eq!(err.code, ErrorCode::Conflict, "{err}");
        assert_eq!(tree(&fx.local), want, "all of its files or none");
    }
    assert!(archive::verify_archive(&fx.dirs, &fx.inst, id).is_ok());
}

/// An archive also holds Kiln's records as they were on its day (for the old `characters` file: every character's).
/// Freeing the "slot" never took them out of the game folder, so the ones there are the newer ones.
#[test]
fn an_old_copy_brings_back_none_of_kilns_records() {
    let fx = fixture("records");
    let live = fx.inst.path.join("kiln/data");
    put(&live.join("characters/aa.json"), b"today");
    put(&live.join("worlds/3ad85aea/9/world.json"), b"today");
    let before = tree(&live);
    let old = [("default/migrated/characters", "old characters"), ("default/migrated/characters-index", "{\"latest\":0}")];
    write_archive(&fx, "chars", "character", "legacy-characters", "characters", &old,
        &[("kiln-characters/aa.json", "three days ago"), ("kiln-characters/bb.json", "a character deleted since")]);
    write_archive(&fx, "world", "world", "legacy-hex", "3ad85aea", ARCHIVED, &[("kiln-worlds/3ad85aea/9/world.json", "three days ago")]);
    for (rel, _) in old.iter().chain(ARCHIVED) {
        fs::remove_file(fx.local.join(rel)).unwrap();
    }
    for id in ["chars", "world"] {
        archive::restore_archive_in(&fx.dirs, &fx.inst, &fx.saves, id, None, true, &|| Ok(false)).unwrap();
    }
    assert_eq!(tree(&live), before);
    for (rel, text) in old.iter().chain(ARCHIVED) {
        assert_eq!(fs::read(fx.local.join(rel)).unwrap(), text.as_bytes(), "{rel}");
    }
}

#[test]
fn an_old_copy_never_lands_in_another_save_folder() {
    let fx = fixture("gone");
    earlier_archive(&fx, "20261221T203034Z-world-slot-1");
    // the folder it came from is not listed any more; Steam's remote/, where a file of that name is a live save, is
    let remote = fx.root.join("steam/userdata/1/1203620/remote");
    put(&remote.join("world0.ksd"), b"cloud world");
    let steam = vec![SaveDir { label: "steam-1".into(), path: remote.clone(), steam_id: Some("1".into()), recursive: false }];
    let id = "20261221T203034Z-world-slot-1";
    assert_eq!(archive::slot_options_in(&fx.dirs, &fx.inst, &steam, id).unwrap_err().code, ErrorCode::Refused);
    let err = archive::restore_archive_in(&fx.dirs, &fx.inst, &steam, id, None, true, &|| Ok(false)).unwrap_err();
    assert_eq!(err.code, ErrorCode::Refused, "{err}");
    assert_eq!(tree(&remote), BTreeMap::from([("world0.ksd".to_string(), b"cloud world".to_vec())]));
}

#[test]
fn a_profile_switch_leaves_the_old_copies_where_they_are() {
    let fx = fixture("profiles");
    let creative = profile::create(&fx.dirs, "Creative", None).unwrap();
    let to_creative = SaveOwner::Profile { profile_id: creative.id.clone() };
    profile_saves::set_profile_isolation_in(
        &fx.dirs, &creative.id, Some((&fx.inst, &fx.saves)), true, Some(SeedMode::Empty), &|| Ok(false),
    )
    .unwrap();
    let before = tree(&fx.local);
    profile_saves::sync_for_owner_in(&fx.dirs, &fx.inst, &fx.saves, &to_creative, &|| Ok(false)).unwrap();
    let now = tree(&fx.local);
    assert_eq!(old_of(&now), old_of(&before), "the other profile's live saves went, the old copies did not");
    assert!(!now.contains_key("default/world1.ksd") && !now.contains_key("default/character0.ksd"), "{:?}", now.keys());

    // a set an older launcher kept took the old copies along: switching back brings back what is missing
    fs::remove_file(fx.local.join("default/migrated/3bd85c7d")).unwrap();
    profile_saves::sync_for_owner_in(&fx.dirs, &fx.inst, &fx.saves, &SaveOwner::Shared, &|| Ok(false)).unwrap();
    assert_eq!(tree(&fx.local), before);
}

/// Two profiles whose worlds the game converted apart: both have old copies of the same names. A launcher before
/// 0.2.0-dev.33.33 kept each one's in its own set (they went out of the game folder with the other profile's worlds).
#[test]
fn switching_there_and_back_keeps_every_version_of_an_old_copy() {
    let fx = fixture("versions");
    let world = fx.local.join("default/migrated/3ad85aea");
    let only_theirs = fx.local.join("default/migrated/36d8549e");
    let creative = profile::create(&fx.dirs, "Creative", None).unwrap();
    let to_creative = SaveOwner::Profile { profile_id: creative.id.clone() };
    put(&world, b"creative's old world");
    put(&only_theirs, b"only creative's");
    profile_saves::set_profile_isolation_in(
        &fx.dirs, &creative.id, Some((&fx.inst, &fx.saves)), true, Some(SeedMode::CopyCurrent), &|| Ok(false),
    )
    .unwrap();
    fs::remove_file(&only_theirs).unwrap();
    put(&world, b"old world one");
    let shared = tree(&fx.local);

    let switch = |to: &SaveOwner| {
        let before = tree(&fx.local);
        let from = profile_saves::read_owner_state(&fx.dirs, &fx.inst.id).unwrap().active;
        profile_saves::sync_for_owner_in(&fx.dirs, &fx.inst, &fx.saves, to, &|| Ok(false)).unwrap();
        // whatever a switch writes over is whole in the set of the profile it leaves
        let set = tree(&profile_saves::stash_dir(&fx.dirs, &fx.inst.id, &from).join("local"));
        for (rel, bytes) in old_of(&before) {
            assert_eq!(set.get(rel).map(Vec::as_slice), Some(bytes), "{rel}");
        }
    };
    // no automatic backup is needed for any of it
    let no_backups = || for b in saves::backups(&fx.dirs, &fx.inst).unwrap() { saves::delete(&fx.dirs, &fx.inst, &b.id).unwrap(); };
    for _ in 0..2 {
        switch(&to_creative);
        no_backups();
        assert_eq!(fs::read(&world).unwrap(), b"creative's old world");
        assert_eq!(fs::read(&only_theirs).unwrap(), b"only creative's");
        switch(&SaveOwner::Shared);
        no_backups();
        let mut want = shared.clone();
        want.insert("default/migrated/36d8549e".into(), b"only creative's".to_vec());
        assert_eq!(tree(&fx.local), want, "every file of its own is back; the other's stays beside them");
    }
}

/// The name counts only below the save folder, and only the whole name.
#[test]
fn a_live_save_is_never_taken_for_an_old_copy() {
    let fx = fixture("names");
    let saved_games = fx.root.join("migrated/Migrated");
    for rel in ["default/world1.ksd", "my-migrated/world2.ksd", "migrated2/world3.ksd", "migrated.old/3ad85aea"] {
        put(&saved_games.join(rel), b"live");
    }
    put(&saved_games.join("migrated"), b"a file of that name");
    let saves = vec![SaveDir { label: "local".into(), path: saved_games.clone(), steam_id: None, recursive: true }];
    let mut got: Vec<String> = archive::list_slots_in(&fx.inst, &saves).unwrap().into_iter().map(|s| s.slot_key).collect();
    got.sort();
    assert_eq!(got, ["3ad85aea", "world1", "world2", "world3"]);
    assert_eq!(saves::list_in(&saves).unwrap().len(), 5);
    assert!(archive::old_copies_in(&saves).unwrap().is_empty());
}

#[test]
fn a_folder_with_only_old_copies_is_backed_up_and_guarded_before_a_restore() {
    let fx = fixture("only-old");
    for (rel, _) in LIVE {
        fs::remove_file(fx.local.join(rel)).unwrap();
    }
    let before = tree(&fx.local);
    let b = saves::backup_from(&fx.dirs, &fx.inst, &fx.saves, BackupReason::Manual, None, None).unwrap();
    assert_eq!(b.files as usize, OLD.len());
    put(&fx.local.join("default/migrated/3ad85aea"), b"changed since");
    saves::restore_to(&fx.dirs, &fx.inst, &fx.saves, &b.id).unwrap();
    assert_eq!(tree(&fx.local), before);
    let guard = saves::backups(&fx.dirs, &fx.inst).unwrap().into_iter().find(|b| b.reason == BackupReason::Restore).unwrap();
    saves::restore_to(&fx.dirs, &fx.inst, &fx.saves, &guard.id).unwrap();
    assert_eq!(fs::read(fx.local.join("default/migrated/3ad85aea")).unwrap(), b"changed since");
}

/// With Steam Cloud the game writes its old copies to `remote/migrated/` and has Steam forget them: no other PC and no
/// cloud has them.
#[test]
fn steams_old_copies_are_in_the_backups_and_in_no_profile_set() {
    let fx = fixture("steam");
    let remote = fx.root.join("steam/userdata/1/1203620/remote");
    for (rel, text) in [("world0.ksd", "cloud world"), ("migrated/3ad85aea-1", "old cloud world"), ("migrated/3ad85aea-index", "{}"),
        ("migrated/characters", "old cloud characters"), ("backup/world0.ksd.backup-0", "rolling"), ("other/3bd85c7d", "a player's")] {
        put(&remote.join(rel), text.as_bytes());
    }
    let steam = vec![SaveDir { label: "steam-1".into(), path: remote.clone(), steam_id: Some("1".into()), recursive: false }];
    let slots: Vec<String> = archive::list_slots_in(&fx.inst, &steam).unwrap().into_iter().map(|s| s.slot_key).collect();
    assert_eq!(slots, ["world0"]);
    assert_eq!(saves::list_in(&steam).unwrap().len(), 1);
    let old = archive::old_copies_in(&steam).unwrap();
    assert_eq!(old.iter().map(|o| (PathBuf::from(&o.folder), o.count)).collect::<Vec<_>>(), [(remote.join("migrated"), 2)]);

    let before = tree(&remote);
    let b = saves::backup_from(&fx.dirs, &fx.inst, &steam, BackupReason::Manual, None, None).unwrap();
    assert_eq!(b.files, 4, "the live world and the three old copies");
    fs::remove_dir_all(remote.join("migrated")).unwrap();
    saves::restore_to(&fx.dirs, &fx.inst, &steam, &b.id).unwrap();
    assert_eq!(tree(&remote), before);

    // a switch neither moves them nor puts them into a set (an earlier launcher refuses a set with a sub folder there)
    let creative = profile::create(&fx.dirs, "Creative", None).unwrap();
    let to_creative = SaveOwner::Profile { profile_id: creative.id.clone() };
    profile_saves::set_profile_isolation_in(
        &fx.dirs, &creative.id, Some((&fx.inst, &steam)), true, Some(SeedMode::Empty), &|| Ok(false),
    )
    .unwrap();
    let mut without_world = before.clone();
    without_world.remove("world0.ksd");
    profile_saves::sync_for_owner_in(&fx.dirs, &fx.inst, &steam, &to_creative, &|| Ok(false)).unwrap();
    assert_eq!(tree(&remote), without_world);
    let set = tree(&profile_saves::stash_dir(&fx.dirs, &fx.inst.id, &SaveOwner::Shared).join("steam-1"));
    assert_eq!(set.keys().collect::<Vec<_>>(), ["world0.ksd"]);
    profile_saves::sync_for_owner_in(&fx.dirs, &fx.inst, &steam, &SaveOwner::Shared, &|| Ok(false)).unwrap();
    assert_eq!(tree(&remote), before);
}

#[test]
fn the_voxel_check_reads_no_old_copy() {
    let fx = fixture("voxel");
    put(&fx.local.join("default/migrated/world0.ksd"), b"not a world the game loads");
    fs::remove_file(fx.local.join("default/world1.ksd")).unwrap();
    let report = saves::voxel_envelope::scan_dirs(&fx.saves);
    assert!(!report.incomplete && report.unchecked_worlds.is_empty(), "{report:?}");
}

#[cfg(feature = "zip")]
#[test]
fn a_transfer_carries_the_old_copies_and_never_puts_one_among_live_saves() {
    use kiln_manage::saves::transfer::{self, TransferScope};
    let fx = fixture("transfer");
    let zip = fx.root.join("move.zip");
    transfer::export_transfer_in(&fx.dirs, &fx.inst, &fx.saves, &zip, TransferScope::Full, &|| Ok(false)).unwrap();

    // another PC with its Saved Games folder: everything lands where it was
    let other = fx.root.join("other");
    fs::create_dir_all(&other).unwrap();
    let local = vec![SaveDir { label: "local".into(), path: other.clone(), steam_id: None, recursive: true }];
    transfer::import_transfer_in(&fx.dirs, &fx.inst, &local, &zip, false, &|| Ok(false)).unwrap();
    let got = tree(&other);
    assert_eq!(old_of(&got), old_of(&tree(&fx.local)));

    // only Steam's remote/ there: a live save goes to its top folder as before, an old copy to `migrated`, as the game's own
    let remote = fx.root.join("steam/userdata/1/1203620/remote");
    put(&remote.join("migrated/3ad85aea"), b"that PC's own old world");
    let steam = vec![SaveDir { label: "steam-1".into(), path: remote.clone(), steam_id: Some("1".into()), recursive: false }];
    let err = transfer::import_transfer_in(&fx.dirs, &fx.inst, &steam, &zip, false, &|| Ok(false)).unwrap_err();
    assert_eq!(err.code, ErrorCode::Conflict, "{err}");
    transfer::import_transfer_in(&fx.dirs, &fx.inst, &steam, &zip, true, &|| Ok(false)).unwrap();
    let got = tree(&remote);
    let mut want = BTreeMap::from([("world1.ksd".to_string(), b"new world".to_vec()), ("character0.ksd".to_string(), b"new character".to_vec())]);
    want.extend(OLD.iter().map(|(rel, text)| (format!("migrated/{}", rel.rsplit('/').next().unwrap()), text.as_bytes().to_vec())));
    assert_eq!(got, want);
    // what the import wrote over is in the backup made before it
    let guard = saves::backups(&fx.dirs, &fx.inst).unwrap().into_iter().find(|b| b.reason != BackupReason::Manual).unwrap();
    saves::restore_to(&fx.dirs, &fx.inst, &steam, &guard.id).unwrap();
    assert_eq!(fs::read(remote.join("migrated/3ad85aea")).unwrap(), b"that PC's own old world");
}

/// The game can have moved one name away twice, in two of its save folders. In Steam's `remote/` both would go to one place.
#[cfg(feature = "zip")]
#[test]
fn a_transfer_keeps_two_old_copies_of_one_name() {
    use kiln_manage::saves::transfer::{self, TransferScope};
    let fx = fixture("transfer-twice");
    put(&fx.local.join("migrated/3ad85aea"), b"old world one, from the folder above");
    let zip = fx.root.join("move.zip");
    transfer::export_transfer_in(&fx.dirs, &fx.inst, &fx.saves, &zip, TransferScope::Full, &|| Ok(false)).unwrap();

    let remote = fx.root.join("steam/userdata/1/1203620/remote");
    fs::create_dir_all(&remote).unwrap();
    let steam = vec![SaveDir { label: "steam-1".into(), path: remote.clone(), steam_id: Some("1".into()), recursive: false }];
    transfer::import_transfer_in(&fx.dirs, &fx.inst, &steam, &zip, false, &|| Ok(false)).unwrap();
    let got = tree(&remote);
    assert_eq!(got.len(), LIVE.len() - 1 + OLD.len() + 1, "{got:?}");
    let mut both = [got["migrated/3ad85aea"].clone(), got["migrated/2/3ad85aea"].clone()];
    both.sort();
    assert_eq!(both, [b"old world one".to_vec(), b"old world one, from the folder above".to_vec()]);
    // and the backups see them there
    let b = saves::backup_from(&fx.dirs, &fx.inst, &steam, BackupReason::Manual, None, None).unwrap();
    assert_eq!(b.files as usize, got.len());
}
