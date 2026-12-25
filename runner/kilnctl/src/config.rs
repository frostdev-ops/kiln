// SPDX-License-Identifier: MIT
//! Instance files: `~/.config/kiln/instances/<name>.toml` (`$XDG_CONFIG_HOME` respected). Shims over
//! kiln_manage::server::instance.
use crate::util::Km;
use anyhow::Result;
use std::path::Path;

#[allow(unused_imports)]
pub use kiln_manage::server::instance::{
    DEFAULT_PORT, InitSpec, Instance, Kiln, Policy, compiled_source, instance_file, instances_dir, render,
};

/// `--policy` on the command line (the same values and help texts as kiln_manage's Policy).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, clap::ValueEnum)]
pub enum PolicyArg {
    /// Warn and continue on unverified server builds
    #[default]
    Ask,
    /// Hooks only on builds with a verified record (kiln/sigdb/builds/server/<sha256>.json)
    VerifiedOnly,
    /// Also on unverified builds (labs)
    Any,
}

impl From<PolicyArg> for Policy {
    fn from(p: PolicyArg) -> Policy {
        match p {
            PolicyArg::Ask => Policy::Ask,
            PolicyArg::VerifiedOnly => Policy::VerifiedOnly,
            PolicyArg::Any => Policy::Any,
        }
    }
}

/// Instance names double as systemd instance names (`kiln@<name>`) and file names.
pub fn validate_name(name: &str) -> Result<()> {
    kiln_manage::server::instance::validate_name(name).km()
}

pub fn parse(name: &str, file: &Path, text: &str, home: &Path) -> Result<Instance> {
    kiln_manage::server::instance::parse(name, file, text, home).km()
}

/// The instance; its `steamcmd` key (0.2.0-dev.31.31) becomes the SteamCMD this kilnctl runs.
pub fn load(name: &str) -> Result<Instance> {
    let inst = kiln_manage::server::instance::load(name).km()?;
    use_steamcmd(&inst)?;
    Ok(inst)
}

/// `steamcmd = "<path>"` of the instance file: checked (never run) and used for every SteamCMD call of this process;
/// absent: `steamcmd` on PATH.
pub fn use_steamcmd(inst: &Instance) -> Result<()> {
    let p = match &inst.steamcmd {
        Some(p) => Some(kiln_manage::server::steamcmd::check_program(&p.display().to_string())
            .map_err(|e| anyhow::anyhow!("{}: steamcmd: {}", inst.file.display(), e.message))?),
        None => None,
    };
    kiln_manage::server::steamcmd::set_program(p);
    Ok(())
}

/// Names of all instance files.
pub fn list() -> Vec<String> {
    kiln_manage::server::instance::names()
}

// Unix: kilnctl's Wine instances (Unix paths, tar, /proc); on Windows kilnctl only bundles, installs and administers.
#[cfg(all(test, unix))]
mod tests {
    use super::*;
    use crate::wine::WineSpec;
    use std::path::PathBuf;
    use std::time::Duration;

    const H: &str = "/home/u";

    fn p(text: &str) -> Result<Instance> {
        parse("t1", Path::new("/cfg/t1.toml"), text, Path::new(H))
    }

    #[test]
    fn names() {
        for ok in ["a", "kilnctl-test", "srv_2", "9lives"] {
            assert!(validate_name(ok).is_ok(), "{ok}");
        }
        for bad in ["", "-x", "_x", "A", "a b", "a/b", "a.b", "a@b", &"x".repeat(49)] {
            assert!(validate_name(bad).is_err(), "{bad}");
        }
    }

    #[test]
    fn minimal_defaults() {
        let i = p("dir = \"~/srv/x\"\n").unwrap();
        assert_eq!(i.dir, PathBuf::from("/home/u/srv/x"));
        assert_eq!(i.prefix, PathBuf::from("/home/u/srv/x.pfx"));
        assert_eq!(i.backup_dir, PathBuf::from("/home/u/srv/x.backups"));
        assert_eq!(i.wine, WineSpec::GeLatest);
        assert_eq!(i.query_port, DEFAULT_PORT);
        assert_eq!(i.stop_timeout, Duration::from_secs(90));
        assert_eq!(i.kiln.policy, Policy::Ask);
        if i.kiln.source.as_os_str().is_empty() {
            assert!(i.kiln.build.as_os_str().is_empty()); // a release build knows no source tree
        } else {
            assert_eq!(i.kiln.build, i.kiln.source.join("native/build"));
        }
        assert!(!i.kiln.samples);
        assert_eq!(i.unit(), "kiln@t1.service");
    }

    #[test]
    fn a_legacy_instance_default_is_ask_and_a_marked_opt_out_is_kept() {
        let legacy = "dir = \"~/srv/x\"\n[kiln]\npolicy = \"verified-only\"\n";
        assert_eq!(p(legacy).unwrap().kiln.policy, Policy::Ask);
        assert_eq!(p(&format!("{legacy}policy_explicit = true\n")).unwrap().kiln.policy, Policy::VerifiedOnly);
    }

    #[test]
    fn steamcmd_key() {
        assert_eq!(p("dir = \"/srv/e\"\n").unwrap().steamcmd, None);
        let i = p("dir = \"/srv/e\"\nsteamcmd = \"~/steamcmd/steamcmd.sh\"\n").unwrap();
        assert_eq!(i.steamcmd, Some(PathBuf::from("/home/u/steamcmd/steamcmd.sh")));
        assert!(p("dir = \"/srv/e\"\nsteamcmd = \"steamcmd.sh\"\n").unwrap_err().to_string().contains("absolute"));
        // used for this process's SteamCMD calls once checked: a path with nothing there is refused, not run
        let gone = Instance { steamcmd: Some(PathBuf::from("/nonexistent/steamcmd.sh")), ..i };
        assert!(use_steamcmd(&gone).unwrap_err().to_string().contains("steamcmd: nothing at /nonexistent/steamcmd.sh"));
    }

    #[test]
    fn full_file() {
        let i = p(r#"
dir = "/srv/e/"
prefix = "/srv/pfx/e"
wine = "ge:GE-Proton11-11-x86_64"
query_port = 25760
backup_dir = "~/bk"
require_ntsync = false
stop_timeout = 120
[kiln]
source = "/src/kiln"
build = "/src/kiln/.out/w"
policy = "any"
samples = true
[env]
WINEDEBUG = "+seh"
"#)
        .unwrap();
        assert_eq!(i.dir, PathBuf::from("/srv/e"));
        assert_eq!(i.prefix, PathBuf::from("/srv/pfx/e"));
        assert_eq!(i.wine, WineSpec::Ge("GE-Proton11-11-x86_64".into()));
        assert_eq!(i.query_port, 25760);
        assert_eq!(i.backup_dir, PathBuf::from("/home/u/bk"));
        assert_eq!(i.stop_timeout, Duration::from_secs(120));
        assert_eq!(i.kiln.source, PathBuf::from("/src/kiln"));
        assert_eq!(i.kiln.build, PathBuf::from("/src/kiln/.out/w"));
        assert_eq!(i.kiln.policy, Policy::Any);
        assert!(i.kiln.samples);
        assert_eq!(i.env["WINEDEBUG"], "+seh");
    }

    #[test]
    fn rejects() {
        let bad = [
            "",                                                                     // no dir
            "dir = \"rel/x\"",                                                      // relative
            "dir = \"/x\"\nprefix = \"/x\"",                                        // same folder
            "dir = \"/x\"\nquery_port = 80",                                        // privileged port
            "dir = \"/x\"\nquery_port = 70000",                                     // not a u16
            "dir = \"/x\"\nstop_timeout = 1",                                       // too short for a save
            "dir = \"/x\"\nwine = \"wine\"",                                        // not ge/system/absolute
            "dir = \"/x\"\nbogus = 1",                                              // unknown key
            "dir = \"/x\"\n[kiln]\npolicy = \"sometimes\"",                         // bad policy
            "dir = \"/x\"\n[env]\nWINEPREFIX = \"/y\"",                             // prefix comes from prefix=
            "dir = \"/x\"\n[env]\nWINEDLLOVERRIDES = \"mscoree=;dinput8=n,b\"",     // mscoree disabled
            "dir = \"/x\"\n[env]\n\"A-B\" = \"1\"",                                 // not a variable name
            "dir = \"~/.local/share/Steam/steamapps/common/EnshroudedServer\"",     // Steam client library
            "dir = \"/x\"\nprefix = \"/s/steamapps/compatdata/2278520/pfx\"",        // Proton prefix
        ];
        for t in bad {
            assert!(p(t).is_err(), "accepted: {t:?}");
        }
    }

    #[test]
    fn render_round_trips() {
        let wine = WineSpec::Ge("GE-Proton11-11-x86_64".into());
        let text = render(&InitSpec {
            name: "t1",
            dir: Path::new("/srv/with \"quote\""),
            prefix: Path::new("/srv/t1.pfx"),
            wine: &wine,
            port: 25760,
            backup_dir: Path::new("/srv/t1.backups"),
            source: Path::new("/src/kiln"),
            build: Path::new("/src/kiln/native/build"),
            policy: Policy::Any,
            samples: false,
        });
        let i = p(&text).unwrap();
        assert_eq!(i.dir, PathBuf::from("/srv/with \"quote\""));
        assert_eq!(i.wine, wine);
        assert_eq!(i.query_port, 25760);
        assert_eq!(i.kiln.policy, Policy::Any);
        assert!(i.env.is_empty());
    }

    // A released launcher has no source tree: "New server" rendered `source = ""`, which parse refused
    // ("kiln.source must be an absolute path (or ~/...), not \"\"").
    #[test]
    fn render_without_a_source_tree() {
        let wine = WineSpec::GeLatest;
        let text = render(&InitSpec {
            name: "t1",
            dir: Path::new("/srv/t1"),
            prefix: Path::new("/srv/t1.pfx"),
            wine: &wine,
            port: 15637,
            backup_dir: Path::new("/srv/t1.backups"),
            source: Path::new(""),
            build: Path::new("native/build"),
            policy: Policy::VerifiedOnly,
            samples: false,
        });
        assert!(text.contains("# source = "), "{text}");
        assert!(text.contains("# build = "), "{text}");
        let i = p(&text).unwrap();
        assert!(i.kiln.source.as_os_str().is_empty() || i.kiln.source == compiled_source());
        // files already written with empty values parse too
        let i = p("dir = \"/srv/t1\"\n[kiln]\nsource = \"\"\nbuild = \"\"\n").unwrap();
        assert_eq!(i.dir, PathBuf::from("/srv/t1"));
        assert!(p("dir = \"/srv/t1\"\n[kiln]\nsource = \"rel/path\"\n").is_err());
    }
}
