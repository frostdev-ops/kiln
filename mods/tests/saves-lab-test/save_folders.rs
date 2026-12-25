// SPDX-License-Identifier: MIT
//! Lab (0.2.0-dev.33.33): backup, delete and restore of save folders with the game's `migrated` folders in them,
//! through kiln_manage in the order the launcher's commands call it. No Steam and no game: a made-up Steam folder and
//! game folder under the temp folder, filled with world files a lab's dedicated server wrote.
//!
//! Not part of the crate: copy into crates/kiln-manage/tests/ and run with
//! `SAVES_LAB_WORLDS=<folder of savegame folders> cargo test -p kiln-manage --test <name> -- --nocapture`.
//! `SAVES_LAB_PLANT=1` leaves Steam's folder out of the backup, so the checks must fail.

use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::paths::DataDirs;
use kiln_manage::saves::archive;
use kiln_manage::saves::{self, BackupReason};
use kiln_manage::steam::{SteamFlavor, SteamRoot};
use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};

struct Report {
    failed: Vec<String>,
}

impl Report {
    fn check(&mut self, ok: bool, what: &str, note: impl std::fmt::Display) {
        println!("save-folders: {} {what}: {note}", if ok { "PASS" } else { "FAIL" });
        if !ok {
            self.failed.push(what.to_string());
        }
    }

    fn info(&self, what: &str, note: impl std::fmt::Display) {
        println!("save-folders: INFO {what}: {note}");
    }
}

type Tree = BTreeMap<String, Vec<u8>>;

/// Every file under `dir`, '/' separated, with its content.
fn tree(dir: &Path) -> Tree {
    fn walk(dir: &Path, prefix: &str, out: &mut Tree) {
        let Ok(rd) = fs::read_dir(dir) else { return };
        for e in rd.flatten() {
            let rel = format!("{prefix}{}", e.file_name().to_string_lossy());
            if e.file_type().unwrap().is_dir() {
                walk(&e.path(), &format!("{rel}/"), out);
            } else {
                out.insert(rel, fs::read(e.path()).unwrap());
            }
        }
    }
    let mut out = Tree::new();
    walk(dir, "", &mut out);
    out
}

fn put(path: &Path, bytes: &[u8]) {
    fs::create_dir_all(path.parent().unwrap()).unwrap();
    fs::write(path, bytes).unwrap();
}

/// What is missing from `now` or has other bytes there, and what `now` has that `then` had not.
fn differ(then: &Tree, now: &Tree) -> (Vec<String>, Vec<String>) {
    let lost = then.iter().filter(|(k, v)| now.get(*k) != Some(*v)).map(|(k, _)| k.clone()).collect();
    let extra = now.keys().filter(|k| !then.contains_key(*k)).cloned().collect();
    (lost, extra)
}

fn short(v: &[String]) -> String {
    let head: Vec<&str> = v.iter().take(6).map(String::as_str).collect();
    format!("{} file(s){}{}", v.len(), if v.is_empty() { "" } else { ": " }, head.join(", "))
}

/// Steam's `remote/default/migrated/`: the game does not write it and no released launcher did (33.32's import put
/// files flat into `remote/`). Measured apart and left out of the comparisons.
const STRAY: &str = "steam/default/";

struct Fx {
    root: PathBuf,
    dirs: DataDirs,
    inst: GameInstall,
    roots: Vec<SteamRoot>,
    /// Steam's `userdata/<id>/1203620/remote`
    remote: PathBuf,
    /// `Saved Games/keen games/Enshrouded` in the prefix
    local: PathBuf,
}

impl Fx {
    /// The three folders a restore writes to, as one tree.
    fn everything(&self) -> Tree {
        let mut out = Tree::new();
        for (label, dir) in [("steam", &self.remote), ("local", &self.local), ("kiln", &self.inst.path.join("kiln/data"))] {
            out.extend(tree(dir).into_iter().map(|(k, v)| (format!("{label}/{k}"), v)));
        }
        out.retain(|k, _| !k.starts_with(STRAY));
        out
    }

    /// The launcher's saves_backup.
    fn backup(&self) -> kiln_manage::Result<saves::SaveBackup> {
        let mut found = saves::backup_dirs_in(&self.inst, &self.roots);
        if std::env::var_os("SAVES_LAB_PLANT").is_some() {
            found.retain(|d| d.steam_id.is_none());
        }
        saves::backup_from(&self.dirs, &self.inst, &found, BackupReason::Manual, None, None)
    }

    /// The launcher's saves_restore: the folders are looked for again at this moment.
    fn restore(&self, id: &str) -> kiln_manage::Result<()> {
        let found = saves::backup_dirs_in(&self.inst, &self.roots);
        saves::restore_to(&self.dirs, &self.inst, &found, id)
    }
}

/// The world files of one savegame folder: names as the game wrote them.
fn world_files(dir: &Path) -> Vec<(String, Vec<u8>)> {
    tree(dir).into_iter().filter(|(k, _)| !k.contains('/')).collect()
}

fn is_old(rel: &str) -> bool {
    rel.to_ascii_lowercase().contains("migrated/")
}

#[test]
fn save_folders() {
    let mut r = Report { failed: Vec::new() };
    let worlds_dir = PathBuf::from(std::env::var("SAVES_LAB_WORLDS").expect("SAVES_LAB_WORLDS: folder of savegame folders"));
    let mut folders: Vec<PathBuf> =
        fs::read_dir(&worlds_dir).unwrap().flatten().map(|e| e.path()).filter(|p| p.is_dir()).collect();
    folders.sort();
    let worlds: Vec<Vec<(String, Vec<u8>)>> = folders.iter().map(|d| world_files(d)).filter(|w| !w.is_empty()).collect();
    assert!(!worlds.is_empty(), "no world files under {}", worlds_dir.display());
    let live = &worlds[0];
    let other = &worlds[worlds.len() - 1];
    for w in &worlds {
        r.info("real world files", format!("{:?}", w.iter().map(|(n, b)| format!("{n} {}", b.len())).collect::<Vec<_>>()));
    }

    let root = std::env::temp_dir().join(format!("kiln-lab-save-folders-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    let game = root.join("game");
    put(&game.join("enshrouded.exe"), b"MZ");
    let prefix = root.join("prefix");
    let inst = GameInstall {
        id: "lab-save-folders".into(),
        kind: GameKind::Client,
        path: game.clone(),
        exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID,
        library: None,
        platform: Platform::Proton,
        prefix: Some(prefix.clone()),
        build_id: None,
        exe_sha256: None,
        steam_flavor: None,
        path_mode: PathMode::Copy,
        source: "manual".into(),
    };
    let steam = root.join("steam");
    let fx = Fx {
        dirs: DataDirs::at(root.join("data")),
        roots: vec![SteamRoot { path: steam.clone(), flavor: SteamFlavor::Native }],
        remote: steam.join(format!("userdata/123456/{}/remote", inst.app_id)),
        local: prefix.join("drive_c/users/steamuser/Saved Games/keen games/Enshrouded"),
        root: root.clone(),
        inst,
    };

    // the folder forms of the review: the current saves, and old copies everywhere the game or an older launcher put them
    for (name, bytes) in live {
        put(&fx.remote.join(name), bytes);
        put(&fx.local.join("default").join(name), bytes);
    }
    for (name, bytes) in other {
        // not the current world's bytes, so a copy put in the wrong place shows
        let old: Vec<u8> = bytes.iter().copied().chain(*b" old").collect();
        for at in ["migrated", "default/migrated"] {
            put(&fx.remote.join(at).join(name), &old);
        }
        for at in ["default/migrated", "Migrated"] {
            put(&fx.local.join(at).join(name), &old);
        }
    }
    put(&fx.local.join("local_settings.json"), b"{}");
    put(&game.join("kiln/data/characters/lab-character"), b"not a real character record");
    let start = fx.everything();
    let old_count = start.keys().filter(|k| is_old(k)).count();
    r.info("start", format!("{} files, {old_count} of them in a migrated folder", start.len()));

    // --- old copies are no slots
    let found = saves::backup_dirs_in(&fx.inst, &fx.roots);
    let labels: Vec<&str> = found.iter().map(|d| d.label.as_str()).collect();
    r.check(labels.contains(&"steam-123456") && labels.contains(&"local") && labels.contains(&"kiln-characters"),
        "the save folders are found", format!("{labels:?}"));
    let slots = archive::list_slots_in(&fx.inst, &found).unwrap();
    let wrong: Vec<String> = slots.iter().map(|s| s.primary_path.clone())
        .filter(|p| p.to_ascii_lowercase().contains("/migrated/")).collect();
    r.check(!slots.is_empty() && wrong.is_empty(), "no old copy is listed as a save slot",
        format!("{} slots ({:?}), from a migrated folder: {}", slots.len(),
            slots.iter().map(|s| s.slot_key.as_str()).collect::<Vec<_>>(), short(&wrong)));
    let old = archive::old_copies_in(&found).unwrap();
    r.check(old.len() == 3 && old.iter().all(|o| o.count > 0), "the page names the folders of the old copies",
        format!("{:?}", old.iter().map(|o| (o.folder.replace(&*fx.root.to_string_lossy(), ""), o.count)).collect::<Vec<_>>()));

    // --- back up, change, restore
    let b = fx.backup().expect("backup");
    let stray = tree(&fx.remote.join("default")).len();
    r.check(b.files as usize == start.len() || b.files as usize == start.len() + stray, "the backup holds every file",
        format!("{} of {}", (b.files as usize).min(start.len()), start.len()));
    r.info("remote/default/migrated (no released launcher writes it)",
        format!("{} of {stray} files in the backup", (b.files as usize).saturating_sub(start.len())));

    for (k, _) in start.iter().filter(|(k, _)| is_old(k)).take(3) {
        let rel = k.strip_prefix("steam/").map(|k| fx.remote.join(k)).or_else(|| k.strip_prefix("local/").map(|k| fx.local.join(k)));
        fs::remove_file(rel.unwrap()).unwrap();
    }
    for (name, _) in live {
        put(&fx.remote.join(name), b"played on since the backup");
    }
    let changed = fx.everything();
    let (lost, _) = differ(&start, &changed);
    r.check(!lost.is_empty(), "control: the comparison sees changed and removed files", short(&lost));
    let restored = fx.restore(&b.id);
    let (lost, extra) = differ(&start, &fx.everything());
    r.check(restored.is_ok() && lost.is_empty() && extra.is_empty(), "restore after changes brings every file back",
        format!("{restored:?}; missing or different {}, added {}", short(&lost), short(&extra)));

    // --- delete what is in the folders, restore
    let empty = |dir: &Path| {
        for e in fs::read_dir(dir).unwrap().flatten() {
            if e.file_type().unwrap().is_dir() { fs::remove_dir_all(e.path()).unwrap(); } else { fs::remove_file(e.path()).unwrap(); }
        }
    };
    empty(&fx.remote);
    empty(&fx.local);
    fs::remove_dir_all(game.join("kiln/data")).unwrap();
    let restored = fx.restore(&b.id);
    let (lost, extra) = differ(&start, &fx.everything());
    r.check(restored.is_ok() && lost.is_empty() && extra.is_empty(),
        "restore into emptied save folders brings every file back, the migrated folders too",
        format!("{restored:?}; missing or different {}, added {}", short(&lost), short(&extra)));

    // --- delete only Steam's migrated folder (the end-phase step of the review), restore
    fs::remove_dir_all(fx.remote.join("migrated")).unwrap();
    let restored = fx.restore(&b.id);
    let (lost, extra) = differ(&start, &fx.everything());
    r.check(restored.is_ok() && lost.is_empty() && extra.is_empty(), "restore brings a deleted remote/migrated back",
        format!("{restored:?}; missing or different {}, added {}", short(&lost), short(&extra)));

    // --- delete the save folders themselves, restore
    fs::remove_dir_all(&fx.remote).unwrap();
    fs::remove_dir_all(&fx.local).unwrap();
    match fx.restore(&b.id) {
        Ok(()) => {
            let (lost, _) = differ(&start, &fx.everything());
            r.check(lost.is_empty(), "restore after the whole save folders were deleted", short(&lost));
        }
        Err(e) => {
            let (_, extra) = differ(&start, &fx.everything());
            r.info("restore after the whole save folders were deleted", format!("REFUSED ({e}); files written: {}", extra.len()));
            fs::create_dir_all(&fx.remote).unwrap();
            fs::create_dir_all(&fx.local).unwrap();
            let again = fx.restore(&b.id);
            let (lost, extra) = differ(&start, &fx.everything());
            r.check(again.is_ok() && lost.is_empty() && extra.is_empty(),
                "the backup is still whole: with the two folders made again, empty, the restore brings everything back",
                format!("{again:?}; missing or different {}, added {}", short(&lost), short(&extra)));
        }
    }

    // --- archive a live world and free its slot, then restore the archive
    let found = saves::backup_dirs_in(&fx.inst, &fx.roots);
    let slots = archive::list_slots_in(&fx.inst, &found).unwrap();
    let steam_world = slots.iter().find(|s| s.primary_path.starts_with(&*fx.remote.to_string_lossy()));
    match steam_world {
        None => r.check(false, "a live world is listed as a slot", "none in Steam's folder"),
        Some(slot) => {
            let before = fx.everything();
            let a = archive::archive_slot_in(&fx.dirs, &fx.inst, &found, &slot.primary_path, "lab", None, true, &|| Ok(false));
            match a {
                Err(e) => r.check(false, "a live world is archived and its slot freed", e),
                Ok(a) => {
                    let (gone, _) = differ(&before, &fx.everything());
                    r.check(!gone.is_empty() && gone.iter().all(|k| !is_old(k)),
                        "freeing a slot removes the slot's files and no old copy", short(&gone));
                    let back = archive::restore_archive_in(&fx.dirs, &fx.inst, &found, &a.archive.id, None, false, &|| Ok(false));
                    let (lost, extra) = differ(&before, &fx.everything());
                    r.check(back.is_ok() && lost.is_empty(), "restoring the archive brings the world back",
                        format!("{}; missing or different {}, added {}", match &back { Ok(v) => v.restored_slot.clone(), Err(e) => e.to_string() },
                            short(&lost), short(&extra)));
                    archive::delete_archive(&fx.dirs, &fx.inst, &a.archive.id).unwrap();
                }
            }
        }
    }

    // --- delete a backup: only that one goes, and the safety copies made by the restores stay
    let all = saves::backups(&fx.dirs, &fx.inst).unwrap();
    saves::delete(&fx.dirs, &fx.inst, &b.id).unwrap();
    let left = saves::backups(&fx.dirs, &fx.inst).unwrap();
    r.check(left.len() + 1 == all.len() && left.iter().all(|x| x.id != b.id) && !left.is_empty(),
        "deleting a backup removes only that backup", format!("{} of {} left", left.len(), all.len()));
    let before = fx.everything();
    let gone = fx.restore(&b.id);
    let (lost, _) = differ(&before, &fx.everything());
    r.check(gone.is_err() && lost.is_empty(), "restoring the deleted backup is refused and writes nothing",
        format!("{gone:?}; missing or different {}", short(&lost)));

    let _ = fs::remove_dir_all(&fx.root);
    println!("save-folders: RESULT {}", if r.failed.is_empty() { "passed" } else { "failed" });
    assert!(r.failed.is_empty(), "failed: {:?}", r.failed);
}
