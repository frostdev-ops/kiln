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

/// The first old world as a launcher before 0.2.0-dev.33.32 archived and freed it, listed as a world slot: all four of
/// its files.
const ARCHIVED: &[(&str, &str)] = &[
    ("default/migrated/3ad85aea", "old world one"),
    ("default/migrated/3ad85aea-1", "old world one, older"),
    ("default/migrated/3ad85aea-index", "{\"latest\":0}"),
    ("default/migrated/3ad85aea_info", "old world one, info"),
];

/// Writes that archive as the earlier launcher did: the manifest has no word of old copies.
fn earlier_archive(fx: &Fx, id: &str) {
    let dir = archive::archives_root(&fx.dirs, &fx.inst).join(id);
    let (mut entries, mut rows, mut total) = (Vec::new(), String::new(), 0);
    for (rel, text) in ARCHIVED {
        put(&dir.join("local").join(rel), text.as_bytes());
        let (size, sha) = (text.len(), hash::sha256_hex(text.as_bytes()));
        rows.push_str(&format!("slot|local|{rel}|{size}|{sha}\n"));
        entries.push(serde_json::json!({ "role": "slot", "dir": "local", "rel": rel, "source": "x", "size": size, "sha256": sha }));
        total += size;
    }
    let manifest = serde_json::json!({
        "format": 1, "id": id, "gameId": fx.inst.id, "name": "World slot 1", "kind": "world", "slotFormat": "legacy-hex",
        "originalSlot": "3ad85aea", "originalSlotIndex": 0, "sourceDirLabel": "local", "sourceSubdir": "default/migrated",
        "created": "2026-12-21T20:30:34Z", "freedSlot": true, "hasKilnData": false, "files": ARCHIVED.len(), "bytes": total,
        "manifestSha256": hash::sha256_hex(rows.as_bytes()),
        "entries": entries,
    });
    fs::write(dir.join("archive.json"), serde_json::to_vec_pretty(&manifest).unwrap()).unwrap();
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

    // there again: replaced only when confirmed, and no other file of the folder is deleted for it
    let err = restore(None, false).unwrap_err();
    assert_eq!(err.code, ErrorCode::Conflict, "{err}");
    put(&fx.local.join("default/migrated/3ad85aea-2"), b"a later rolling file");
    put(&fx.local.join("default/migrated/3ad85aea"), b"changed since");
    restore(None, true).unwrap();
    let mut want = before;
    want.insert("default/migrated/3ad85aea-2".into(), b"a later rolling file".to_vec());
    assert_eq!(tree(&fx.local), want);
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

    // only Steam's remote/ there: a live save goes to its top folder as before, an old copy keeps its folder
    let remote = fx.root.join("steam/userdata/1/1203620/remote");
    fs::create_dir_all(&remote).unwrap();
    let steam = vec![SaveDir { label: "steam-1".into(), path: remote.clone(), steam_id: Some("1".into()), recursive: false }];
    transfer::import_transfer_in(&fx.dirs, &fx.inst, &steam, &zip, false, &|| Ok(false)).unwrap();
    let got = tree(&remote);
    assert!(got.contains_key("world1.ksd"), "{:?}", got.keys());
    assert!(got.keys().all(|k| !k.starts_with("3ad85aea") && !k.starts_with("characters") && k != "3bd85c7d" && k != "38d857c4"), "{:?}", got.keys());
    assert_eq!(old_of(&got), old_of(&tree(&fx.local)));
}
