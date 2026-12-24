//! Tests: an in-memory host. Renames onto something that exists fail (as SFTP and Windows hosts do), folders must be
//! empty to go, every operation is logged, and failures can be injected (a broken connection after N bytes, a refused
//! rename) to check resumes and rollbacks.

use super::path::RPath;
use super::transport::{Entry, Kind, Transport};
use crate::{Error, ErrorCode, Result};
use std::collections::{BTreeMap, BTreeSet};
use std::io::{Read, Write};
use std::sync::{Arc, Mutex};

#[derive(Debug, Clone)]
pub struct Fail {
    /// "put", "get", "head", "rename", "rename_to", "remove_file", "remove_dir", "mkdir", "list", "stat", "reconnect"
    pub op: &'static str,
    /// The path (the source of a rename; its target for "rename_to") must contain this.
    pub path: String,
    /// How many times it fails.
    pub times: u32,
    pub code: ErrorCode,
    /// put/get: the bytes that go through before the connection breaks.
    pub after: Option<usize>,
    /// Matching operations let through before the failures start.
    pub skip: u32,
}

#[derive(Default)]
pub struct State {
    pub files: BTreeMap<String, (Vec<u8>, i64)>,
    pub dirs: BTreeSet<String>,
    pub ops: Vec<String>,
    pub fails: Vec<Fail>,
    pub clock: i64,
    pub hide_dotfiles: bool,
    pub reconnects: u32,
    /// Listings give times to the minute only (FTP's LIST); stat stays exact (MDTM).
    pub coarse_list: bool,
    /// A rename onto this path (exactly) finds that someone put a file there just before (these bytes): refused as
    /// FTP's RNTO answers it ("550 exists", which the client reads as Permission). Once.
    pub race: Option<(String, Vec<u8>)>,
}

#[derive(Clone)]
pub struct Fake(pub Arc<Mutex<State>>);

impl Fake {
    pub fn new() -> Fake {
        let s = State { clock: 1_700_000_000, ..Default::default() };
        Fake(Arc::new(Mutex::new(s)))
    }
    pub fn file(&self, p: &str, data: &[u8]) {
        let mut s = self.0.lock().unwrap();
        let mut parts: Vec<&str> = p.split('/').collect();
        parts.pop();
        let mut cur = String::new();
        for d in parts {
            cur = if cur.is_empty() { d.to_string() } else { format!("{cur}/{d}") };
            s.dirs.insert(cur.clone());
        }
        s.clock += 1;
        let t = s.clock;
        s.files.insert(p.to_string(), (data.to_vec(), t));
    }
    pub fn dir(&self, p: &str) {
        let mut s = self.0.lock().unwrap();
        let mut cur = String::new();
        for d in p.split('/') {
            cur = if cur.is_empty() { d.to_string() } else { format!("{cur}/{d}") };
            s.dirs.insert(cur.clone());
        }
    }
    pub fn read(&self, p: &str) -> Option<Vec<u8>> {
        self.0.lock().unwrap().files.get(p).map(|f| f.0.clone())
    }
    pub fn fail(&self, f: Fail) {
        self.0.lock().unwrap().fails.push(f);
    }
    pub fn ops(&self) -> Vec<String> {
        self.0.lock().unwrap().ops.clone()
    }
    pub fn clear_ops(&self) {
        self.0.lock().unwrap().ops.clear();
    }
    /// Every path (folders end in /), sorted.
    pub fn tree(&self) -> Vec<String> {
        let s = self.0.lock().unwrap();
        let mut v: Vec<String> = s.dirs.iter().map(|d| format!("{d}/")).chain(s.files.keys().cloned()).collect();
        v.sort();
        v
    }
}

fn exists(s: &State, p: &str) -> bool {
    p.is_empty() || s.files.contains_key(p) || s.dirs.contains(p)
}

fn parent(p: &str) -> &str {
    p.rfind('/').map(|i| &p[..i]).unwrap_or("")
}

/// A path starting with `=` matches exactly, else as a part.
fn take_fail(s: &mut State, op: &str, p: &str) -> Option<Fail> {
    let hit = |f: &Fail| f.op == op && f.times > 0 && match f.path.strip_prefix('=') { Some(x) => p == x, None => p.contains(&f.path) };
    let i = s.fails.iter().position(hit)?;
    if s.fails[i].skip > 0 {
        s.fails[i].skip -= 1;
        return None;
    }
    s.fails[i].times -= 1;
    Some(s.fails[i].clone())
}

impl Transport for Fake {
    fn describe(&self) -> String {
        "fake://host".into()
    }
    fn lists_dotfiles(&self) -> bool {
        !self.0.lock().unwrap().hide_dotfiles
    }
    fn list(&mut self, dir: &RPath) -> Result<Option<Vec<Entry>>> {
        let mut s = self.0.lock().unwrap();
        let d = dir.as_str().to_string();
        s.ops.push(format!("list {d}"));
        if let Some(f) = take_fail(&mut s, "list", &d) {
            return Err(Error::new(f.code, "injected"));
        }
        if !d.is_empty() && !s.dirs.contains(&d) {
            return Ok(None);
        }
        let hide = s.hide_dotfiles;
        let under = |k: &str| if d.is_empty() { !k.contains('/') } else { k.starts_with(&format!("{d}/")) && !k[d.len() + 1..].contains('/') };
        let name = |k: &str| k.rsplit('/').next().unwrap().to_string();
        let mut out: Vec<Entry> = s.dirs.iter().filter(|k| under(k)).map(|k| Entry { name: name(k), kind: Kind::Dir, size: 0, mtime: None }).collect();
        let coarse = s.coarse_list;
        out.extend(s.files.iter().filter(|(k, _)| under(k)).map(|(k, v)| Entry { name: name(k), kind: Kind::File, size: v.0.len() as u64,
            mtime: Some(if coarse { v.1 - v.1.rem_euclid(60) } else { v.1 }) }));
        if hide {
            out.retain(|e| !e.name.starts_with('.'));
        }
        out.sort_by(|a, b| a.name.cmp(&b.name));
        Ok(Some(out))
    }
    fn stat(&mut self, p: &RPath) -> Result<Option<Entry>> {
        let mut s = self.0.lock().unwrap();
        let k = p.as_str();
        if let Some(f) = take_fail(&mut s, "stat", k) {
            return Err(Error::new(f.code, "injected"));
        }
        let name = p.name().to_string();
        Ok(if let Some(v) = s.files.get(k) {
            Some(Entry { name, kind: Kind::File, size: v.0.len() as u64, mtime: Some(v.1) })
        } else if k.is_empty() || s.dirs.contains(k) {
            Some(Entry { name, kind: Kind::Dir, size: 0, mtime: None })
        } else {
            None
        })
    }
    fn get(&mut self, p: &RPath, offset: u64, to: &mut dyn Write) -> Result<u64> {
        let (data, fail) = {
            let mut s = self.0.lock().unwrap();
            s.ops.push(format!("get {p}@{offset}"));
            let fail = take_fail(&mut s, "get", p.as_str());
            let data = s.files.get(p.as_str()).map(|v| v.0.clone()).ok_or_else(|| Error::not_found(format!("{p}")))?;
            (data, fail)
        };
        let rest = &data[(offset as usize).min(data.len())..];
        if let Some(f) = fail {
            let n = f.after.unwrap_or(0).min(rest.len());
            to.write_all(&rest[..n]).map_err(|e| Error::new(ErrorCode::Io, e.to_string()))?;
            return Err(Error::new(f.code, "injected: the connection broke"));
        }
        to.write_all(rest).map_err(|e| Error::new(ErrorCode::Io, e.to_string()))?;
        Ok(rest.len() as u64)
    }
    fn head(&mut self, p: &RPath, _n: usize) -> Result<Option<Vec<u8>>> {
        match take_fail(&mut self.0.lock().unwrap(), "head", p.as_str()) {
            Some(f) => Err(Error::new(f.code, "injected")),
            None => Ok(None),
        }
    }
    fn put(&mut self, p: &RPath, offset: u64, from: &mut dyn Read) -> Result<u64> {
        let mut buf = Vec::new();
        from.read_to_end(&mut buf).map_err(|e| Error::new(ErrorCode::Io, e.to_string()))?;
        let mut s = self.0.lock().unwrap();
        let k = p.as_str().to_string();
        s.ops.push(format!("put {k}@{offset}"));
        if !exists(&s, parent(&k)) || s.dirs.contains(&k) {
            return Err(Error::not_found(format!("no folder for {k}")));
        }
        let fail = take_fail(&mut s, "put", &k);
        let mut data = if offset > 0 { s.files.get(&k).map(|v| v.0.clone()).unwrap_or_default() } else { Vec::new() };
        if offset as usize != data.len() {
            return Err(Error::new(ErrorCode::Io, format!("append at {offset}, the file has {}", data.len())));
        }
        let n = match &fail {
            Some(f) => f.after.unwrap_or(0).min(buf.len()),
            None => buf.len(),
        };
        data.extend_from_slice(&buf[..n]);
        s.clock += 1;
        let t = s.clock;
        s.files.insert(k, (data, t));
        if let Some(f) = fail {
            return Err(Error::new(f.code, "injected: the connection broke"));
        }
        Ok(n as u64)
    }
    fn mkdir(&mut self, p: &RPath) -> Result<()> {
        let mut s = self.0.lock().unwrap();
        let k = p.as_str().to_string();
        s.ops.push(format!("mkdir {k}"));
        if let Some(f) = take_fail(&mut s, "mkdir", &k) {
            return Err(Error::new(f.code, "injected"));
        }
        if exists(&s, &k) {
            return Err(Error::new(ErrorCode::AlreadyExists, format!("{k} exists")));
        }
        if !exists(&s, parent(&k)) {
            return Err(Error::not_found(format!("no folder {}", parent(&k))));
        }
        s.dirs.insert(k);
        Ok(())
    }
    fn rename(&mut self, from: &RPath, to: &RPath) -> Result<()> {
        let mut s = self.0.lock().unwrap();
        let (f, t) = (from.as_str().to_string(), to.as_str().to_string());
        s.ops.push(format!("rename {f} -> {t}"));
        if let Some(x) = take_fail(&mut s, "rename", &f) {
            return Err(Error::new(x.code, "injected: rename refused"));
        }
        if let Some(x) = take_fail(&mut s, "rename_to", &t) {
            return Err(Error::new(x.code, "injected: the new name refused"));
        }
        if s.race.as_ref().is_some_and(|(p, _)| *p == t) {
            let (_, data) = s.race.take().unwrap();
            s.clock += 1;
            let at = s.clock;
            s.files.insert(t.clone(), (data, at));
            return Err(Error::new(ErrorCode::Permission, format!("moving {f} to {t}: RNTO: the server answered 550 exists")));
        }
        if !exists(&s, &f) || f.is_empty() {
            return Err(Error::not_found(format!("{f}")));
        }
        if exists(&s, &t) {
            return Err(Error::new(ErrorCode::AlreadyExists, format!("{t} exists")));
        }
        if !exists(&s, parent(&t)) {
            return Err(Error::not_found(format!("no folder {}", parent(&t))));
        }
        let pre = format!("{f}/");
        let moved_files: Vec<String> = s.files.keys().filter(|k| **k == f || k.starts_with(&pre)).cloned().collect();
        for k in moved_files {
            let v = s.files.remove(&k).unwrap();
            s.files.insert(format!("{t}{}", &k[f.len()..]), v);
        }
        let moved_dirs: Vec<String> = s.dirs.iter().filter(|k| **k == f || k.starts_with(&pre)).cloned().collect();
        for k in moved_dirs {
            s.dirs.remove(&k);
            s.dirs.insert(format!("{t}{}", &k[f.len()..]));
        }
        Ok(())
    }
    fn remove_file(&mut self, p: &RPath) -> Result<()> {
        let mut s = self.0.lock().unwrap();
        let k = p.as_str().to_string();
        s.ops.push(format!("rm {k}"));
        if let Some(x) = take_fail(&mut s, "remove_file", &k) {
            return Err(Error::new(x.code, "injected"));
        }
        s.files.remove(&k).map(|_| ()).ok_or_else(|| Error::not_found(k))
    }
    fn remove_dir(&mut self, p: &RPath) -> Result<()> {
        let mut s = self.0.lock().unwrap();
        let k = p.as_str().to_string();
        s.ops.push(format!("rmdir {k}"));
        if let Some(x) = take_fail(&mut s, "remove_dir", &k) {
            return Err(Error::new(x.code, "injected"));
        }
        let pre = format!("{k}/");
        if s.files.keys().any(|f| f.starts_with(&pre)) || s.dirs.iter().any(|d| d.starts_with(&pre)) {
            return Err(Error::new(ErrorCode::Io, format!("{k} is not empty")));
        }
        if !s.dirs.remove(&k) {
            return Err(Error::not_found(k));
        }
        Ok(())
    }
    fn reconnect(&mut self) -> Result<()> {
        let mut s = self.0.lock().unwrap();
        s.reconnects += 1;
        s.ops.push("reconnect".into());
        if let Some(x) = take_fail(&mut s, "reconnect", "") {
            return Err(Error::new(x.code, "injected: login refused"));
        }
        Ok(())
    }
}
