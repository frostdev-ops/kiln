//! Mods that change the game outside Kiln (kiln_manage::outside_mods), through the real add: the add says so and adds
//! them all the same, the Library's entry, Kiln Doctor and the support report name them, and supported mods beside
//! them say nothing.

use kiln_manage::doctor::{self, ScanInput};
use kiln_manage::found::{self, FoundState};
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::library;
use kiln_manage::manifest::ModKind;
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::report::{self, Level, ReportInput};
use kiln_manage::task::NoProgress;
use kiln_manage::{profile, quick};
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn tmp(tag: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("km-outside-mods-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}

fn put(root: &Path, rel: &str, data: &[u8]) -> PathBuf {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(&p, data).unwrap();
    p
}

fn greeneye(t: &Path, id: &str, dll: &str) -> PathBuf {
    let dir = t.join("in").join(id);
    let manifest = format!(r#"{{"id":"{id}","name":"{id}","version":"0.2.0","dll":"{dll}","side":"client","api":2}}"#);
    put(&dir, "mod.json", manifest.as_bytes());
    put(&dir, dll, &build_test_dll(&["GreeneyeModStart"], b""));
    dir
}

fn eml(t: &Path, id: &str) -> PathBuf {
    let dir = t.join("in").join(id);
    put(&dir, "mod.json", format!(r#"{{"id":"{id}","name":"{id}","version":"1.0.0","capabilities":["patch"]}}"#).as_bytes());
    put(&dir, "src/mod.lua", b"return {}");
    dir
}

/// A Windows game with Kiln's folder, and a launcher data folder.
fn game(t: &Path) -> (GameInstall, DataDirs) {
    let game = t.join("game");
    put(&game, "enshrouded.exe", b"MZ");
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    let install = GameInstall {
        id: "g".into(),
        kind: GameKind::Client,
        path: game,
        exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID,
        library: None,
        platform: Platform::Windows,
        prefix: None,
        build_id: None,
        exe_sha256: None,
        steam_flavor: None,
        path_mode: PathMode::Native,
        source: "manual".into(),
    };
    (install, DataDirs::at(t.join("data")))
}

fn doctor_finding(install: &GameInstall, dirs: &DataDirs) -> Option<doctor::DoctorFinding> {
    let input = ScanInput { dirs, install, roots: Some(&[]), install_state: None, steam_prefers_system32: None };
    doctor::scan(&input).findings.into_iter().find(|f| f.id == "outside-mods")
}

fn support_report(install: &GameInstall, dirs: &DataDirs) -> report::Report {
    report::build(&ReportInput {
        install: Some(install.clone()),
        dirs: Some(dirs.clone()),
        tool: "kiln-launcher test".into(),
        roots: Some(Vec::new()),
        deck: Some(false),
        ..Default::default()
    })
}

/// The name the Library's list gives each entry's warning, by id.
fn listed(dirs: &DataDirs) -> Vec<(String, Option<String>)> {
    let mut out: Vec<_> = library::list(dirs, None)
        .unwrap()
        .into_iter()
        .flat_map(|e| e.versions.into_iter().map(move |v| (e.id.clone(), v.outside)))
        .collect();
    out.sort();
    out
}

#[test]
fn an_add_says_so_adds_them_all_the_same_and_doctor_and_the_report_name_them() {
    let t = tmp("add");
    let (install, dirs) = game(&t.0);
    let paths = [
        greeneye(&t.0, "wayfarer-pack", "Wayfarer.dll"),
        eml(&t.0, "rusty_core"),
        greeneye(&t.0, "find", "find.dll"),
        eml(&t.0, "loot-tables-x"),
    ];
    let added = quick::add_with(&dirs, &install, &paths, false, &mut NoProgress).unwrap();
    let mut said = added.import.outside.clone();
    said.sort();
    assert_eq!(said, ["Rusty Core", "Wayfarer"], "{added:?}");
    // a warning only: all four are in the profile, on
    assert_eq!(added.added.len(), 4, "{added:?}");
    let p = profile::get(&dirs, added.profile_id.as_deref().unwrap()).unwrap();
    assert!(p.mods.greeneye.iter().chain(&p.mods.eml).all(|m| m.enabled), "{p:?}");

    assert_eq!(listed(&dirs), [
        ("find".to_string(), None),
        ("loot-tables-x".to_string(), None),
        ("rusty_core".to_string(), Some("Rusty Core".to_string())),
        ("wayfarer-pack".to_string(), Some("Wayfarer".to_string())),
    ]);

    let f = doctor_finding(&install, &dirs).expect("Doctor's line");
    assert_eq!(f.level, Level::Warning);
    assert_eq!(f.args["count"], "2");
    assert!(f.args["mods"].contains("Wayfarer") && f.args["mods"].contains("Rusty Core"), "{f:?}");
    assert!(f.fix.is_none(), "nothing to repair, nothing switched off: {f:?}");

    let r = support_report(&install, &dirs);
    let line: Vec<_> = r.findings.iter().filter(|f| f.id == "outside-mods").collect();
    assert_eq!(line.len(), 1, "{}", r.summary);
    assert!(line[0].text.contains("Wayfarer") && line[0].text.contains("Rusty Core") && line[0].text.contains("frostdev.io/kiln/why#share-author"), "{}", line[0].text);
    assert!(r.summary.contains(&line[0].text), "{}", r.summary);

    // added again: already there, and said again
    let again = quick::add_with(&dirs, &install, &paths[..1], false, &mut NoProgress).unwrap();
    assert_eq!(again.import.outside, ["Wayfarer"]);

    // switched off, Doctor and the report say nothing about them
    let mut off = p.clone();
    off.mods.greeneye.iter_mut().chain(off.mods.eml.iter_mut()).for_each(|m| m.enabled = false);
    let off = profile::save(&dirs, &off).unwrap();
    profile::activate(&dirs, &off.id, &install).unwrap();
    assert!(doctor_finding(&install, &dirs).is_none());
    assert!(support_report(&install, &dirs).findings.iter().all(|f| f.id != "outside-mods"));
}

#[test]
fn supported_mods_alone_say_nothing() {
    let t = tmp("supported");
    let (install, dirs) = game(&t.0);
    // another Greeneye mod, an EML mod that carries Rusty Core's API file, a Kiln mod named like none of them
    let gardens = eml(&t.0, "embervale_night_gardens");
    put(&gardens, "src/rusty_core_api.lua", b"-- used when it is there");
    let paths = [greeneye(&t.0, "find", "find.dll"), gardens, eml(&t.0, "loot-tables-x")];
    let added = quick::add_with(&dirs, &install, &paths, false, &mut NoProgress).unwrap();
    assert!(added.import.outside.is_empty(), "{added:?}");
    assert!(listed(&dirs).iter().all(|(_, o)| o.is_none()), "{:?}", listed(&dirs));
    assert!(doctor_finding(&install, &dirs).is_none());
    assert!(support_report(&install, &dirs).findings.iter().all(|f| f.id != "outside-mods"));
}

#[test]
fn world_edit_is_known_by_its_dll_and_by_the_page_it_came_from() {
    let t = tmp("native");
    let (install, dirs) = game(&t.0);
    // World Edit's xinput1_4.dll alone, and a DLL that says nothing of itself
    let edit = put(&t.0, "in/edit/xinput1_4.dll", &build_test_dll(&["XInputGetState", "XInputSetState"], b"rusty_runtime.log\0mods\\rusty_core\\mod.json"));
    let plain = put(&t.0, "in/plain/plain-tool.dll", &build_test_dll(&["DllMain"], b"nothing"));
    let added = quick::add_with(&dirs, &install, &[edit, plain], false, &mut NoProgress).unwrap();
    assert_eq!(added.import.outside, ["World Edit"], "{added:?}");

    // the same plain DLL, recorded as installed from World Edit's page
    let r = added.import.imported.iter().find(|r| r.kind == ModKind::Native && r.id.starts_with("plain")).expect("the plain DLL");
    let installs = serde_json::json!({"format": 1, "mods": [{"modId": "527", "name": "x", "fileId": "1", "fileName": "x", "versionId": "1",
        "versionGsid": "1", "version": "1", "refs": [r], "installed": "2026-12-24T00:00:00Z", "source": "nxm"}]});
    put(&dirs.root, "nexus/installs.json", serde_json::to_string(&installs).unwrap().as_bytes());
    let pages: Vec<_> = listed(&dirs).into_iter().filter(|(id, _)| id.starts_with("plain")).collect();
    assert_eq!(pages.len(), 1);
    assert_eq!(pages[0].1.as_deref(), Some("World Edit"));
}

#[test]
fn a_mod_the_game_folder_loads_by_itself_is_named_too() {
    let t = tmp("folder");
    let (install, dirs) = game(&t.0);
    put(&install.path, "dinput8.dll", &build_test_dll(&["KilnProxyInfo", "DirectInput8Create"], b""));
    // a mod of the profile, so that the game has one; Wayfarer and another Greeneye mod unpacked into the game folder
    let added = quick::add_with(&dirs, &install, &[eml(&t.0, "loot-tables-x")], false, &mut NoProgress).unwrap();
    for (id, dll) in [("wayfarer-pack", "Wayfarer.dll"), ("find", "find.dll")] {
        let from = greeneye(&t.0, id, dll);
        for file in ["mod.json", dll] {
            put(&install.path, &format!("greeneye/{id}/{file}"), &std::fs::read(from.join(file)).unwrap());
        }
    }
    let mut p = profile::get(&dirs, added.profile_id.as_deref().unwrap()).unwrap();
    let scan = |p: &profile::Profile| {
        let mut mods: Vec<_> = found::scan(&dirs, &install, p).mods.into_iter().map(|m| (m.id.unwrap(), m.state, m.outside)).collect();
        mods.sort_by(|a, b| a.0.cmp(&b.0));
        mods
    };
    // not loaded: the scan knows it (its row shows no mark while it is off), Doctor has no line
    p.dropins.clear();
    p.dropins_engines = true;
    let p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &install).unwrap();
    assert_eq!(scan(&p), [("find".into(), FoundState::Off, None), ("wayfarer-pack".into(), FoundState::Off, Some("Wayfarer".to_string()))]);
    assert!(doctor_finding(&install, &dirs).is_none());
    // the profile loads the folder's Greeneye mods
    let mut p = p.clone();
    p.dropins = vec![ModKind::Greeneye];
    let p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &install).unwrap();
    assert_eq!(scan(&p)[1], ("wayfarer-pack".into(), FoundState::Loads, Some("Wayfarer".to_string())));
    assert_eq!(doctor_finding(&install, &dirs).expect("Doctor's line").args["mods"], "Wayfarer");
    assert!(support_report(&install, &dirs).findings.iter().any(|f| f.id == "outside-mods" && f.text.contains("Wayfarer")));
}

/// Two players' reports (12-18, 12-19): World Edit off in the profile, its helper still named in dinput8-chain.ini and
/// loaded at every start.
#[test]
fn world_edits_helper_in_the_chain_list_is_named_whatever_the_profile_says() {
    let t = tmp("chain");
    let (install, dirs) = game(&t.0);
    put(&install.path, "rusty_boot.dll", &build_test_dll(&["RustyBootStart"], b"rusty_boot.log"));
    assert!(doctor_finding(&install, &dirs).is_none(), "a file nothing loads");
    put(&install.path, "dinput8-chain.ini", b"[Chain]\r\n       rusty_boot.dll");
    assert_eq!(doctor_finding(&install, &dirs).expect("Doctor's line").args["mods"], "World Edit");
    put(&install.path, "dinput8-chain.ini", b"[Chain]\r\n;rusty_boot.dll");
    assert!(doctor_finding(&install, &dirs).is_none(), "switched off there");
    // the names a harmless mod may have too, next to the game
    put(&install.path, "xinput1_4.dll", &build_test_dll(&["XInputGetState"], b"a controller tool"));
    put(&install.path, "Wayfarer.dll", &build_test_dll(&["GreeneyeModStart"], b""));
    assert!(doctor_finding(&install, &dirs).is_none());
}

#[test]
fn a_supported_mod_that_came_with_one_of_them_is_not_marked_by_the_page() {
    let t = tmp("page");
    let (install, dirs) = game(&t.0);
    let paths = [greeneye(&t.0, "wayfarer-pack", "Wayfarer.dll"), greeneye(&t.0, "find", "find.dll")];
    let added = quick::add_with(&dirs, &install, &paths, false, &mut NoProgress).unwrap();
    let installs = serde_json::json!({"format": 1, "mods": [{"modId": "558", "name": "x", "fileId": "1", "fileName": "x", "versionId": "1",
        "versionGsid": "1", "version": "1", "refs": added.import.imported, "installed": "2026-12-24T00:00:00Z", "source": "nxm"}]});
    put(&dirs.root, "nexus/installs.json", serde_json::to_string(&installs).unwrap().as_bytes());
    assert_eq!(listed(&dirs), [("find".to_string(), None), ("wayfarer-pack".to_string(), Some("Wayfarer".to_string()))]);
}
