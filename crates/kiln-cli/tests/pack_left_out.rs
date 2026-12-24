//! `kiln pack` does not ship what a player's game would go on without.
use std::process::Command;

#[test]
fn pack_stops_at_a_block_that_is_not_there() {
    let dir = std::env::temp_dir().join(format!("kiln-cli-pack-left-out-{}", std::process::id()));
    std::fs::create_dir_all(dir.join("blocks")).unwrap();
    std::fs::write(dir.join("Mod.csproj"), r#"<Project Sdk="Kiln.Sdk/0.2.0-dev.33.31" />"#).unwrap();
    std::fs::write(dir.join("kiln.mod.json"), r#"{ "id": "fox-mod", "version": "1.0.0", "clients": "mod" }"#).unwrap();
    std::fs::write(dir.join("blocks/fox.json"), r#"{ "format": 1, "effects": { "bite": { "then": [ "gone" ] } } }"#).unwrap();
    let ran = Command::new(env!("CARGO_BIN_EXE_kiln")).args(["--json", "pack"]).arg(&dir).output().unwrap();
    std::fs::remove_dir_all(&dir).unwrap();
    assert!(!ran.status.success(), "{}", String::from_utf8_lossy(&ran.stdout));
    let out: serde_json::Value = serde_json::from_slice(&ran.stdout).unwrap();
    let codes: Vec<&str> = out["diagnostics"].as_array().unwrap().iter().map(|d| d["code"].as_str().unwrap()).collect();
    assert_eq!(codes, ["KL314"], "{out}");
}
