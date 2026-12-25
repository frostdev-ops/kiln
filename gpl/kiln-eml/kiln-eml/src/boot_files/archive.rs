// SPDX-License-Identifier: GPL-3.0-or-later
//! The game's data as it shipped, read only: the index and the resource stream of `<stem>.kfc`, or of the `.kfc.bak`
//! pair when another loader patched the files (the rule of tools/bootsnap/bootdata/snapshot.py `archive_files`, and one
//! more: a backup that was itself built over the installed files is no original). Nothing is written, locked or created,
//! and no handle refuses another process its writes.
//!
//! Wrong data is worse than none: a resource file shorter than its index says, and files that change while they are
//! read (a loader or an update at work), are refused with the reason.
//!
//! Memory is bounded: a type's resources are held together once one of them is asked for, up to [`HELD_MAX`] in all
//! (a mod reads items one by one in any order, and a chunk of the stream is 8 MiB); the type used longest ago makes
//! room for a new one. A type larger than [`TYPE_MAX`] is read from a cache of [`CHUNKS_KEPT`] chunks.

use std::collections::{HashMap, HashSet};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::SystemTime;

use kfc::container::KFCFile;
use kfc::guid::ResourceId;
use mod_loader::lua::readonly::{BaseRelation, base_relation};

/// Bytes of one type's resources held at most.
const TYPE_MAX: u64 = 96 << 20;
/// Bytes of held resources at most, all types together.
const HELD_MAX: u64 = 160 << 20;
/// Decompressed chunks kept for reads of what is not held.
const CHUNKS_KEPT: usize = 3;
/// One chunk, packed or unpacked, and one resource (the game's chunks are 8 MiB, its resource sizes 24 bits).
const PIECE_MAX: u64 = 64 << 20;
const RESOURCES_MAX: usize = 250_000;
/// The index is refused above this (the client's is 10 MiB).
const INDEX_MAX: u64 = 256 << 20;

/// The files that hold the game's data as it shipped, and which pair they are.
pub struct Files {
    pub index: PathBuf,
    pub resources: PathBuf,
    pub which: &'static str,
}

/// snapshot.py `archive_files`: the backup a loader (kiln-eml too) kept before its first patch, when it is of the installed
/// build (its version string is the live one's) and not built over the installed files (then it holds that loader's
/// changes and they do not: kiln-eml's own backup rule, load.rs `stale_backup`), else the installed pair.
pub fn files(game: &Path, stem: &str) -> Files {
    let plain = game.join(format!("{stem}.kfc"));
    let resources = game.join(format!("{stem}.kfc_resources"));
    let backup = game.join(format!("{stem}.kfc.bak"));
    if backup.is_file() {
        let same = match (KFCFile::get_version_tag(&backup), KFCFile::get_version_tag(&plain)) {
            (Ok(kept), Ok(live)) => kept == live,
            _ => false,
        };
        let index = |path: &Path| KFCFile::from_path(path, false).ok();
        if same && let (Some(kept), Some(live)) = (index(&backup), index(&plain)) && base_relation(&kept, &live) == BaseRelation::Over {
            return Files {
                index: plain,
                resources,
                which: "the installed files (the .kfc.bak there was made from them with changes)",
            };
        }
        if same {
            let kept = game.join(format!("{stem}.kfc_resources.bak"));
            return if kept.is_file() {
                Files { index: backup, resources: kept, which: "the originals kept from before a loader patched them (.kfc.bak)" }
            } else {
                Files { index: backup, resources, which: "the original index kept from before a loader patched it (.kfc.bak)" }
            };
        }
        return Files {
            index: plain,
            resources,
            which: "the installed files (the .kfc.bak there is of another game build)",
        };
    }
    Files { index: plain, resources, which: "the installed files" }
}

/// A file's length and time of change: another one, and somebody wrote to it.
#[derive(Clone, Copy, PartialEq, Eq)]
struct Stamp(u64, Option<SystemTime>);

fn stamp(meta: std::io::Result<std::fs::Metadata>) -> std::io::Result<Stamp> {
    meta.map(|m| Stamp(m.len(), m.modified().ok()))
}

fn file_name(path: &Path) -> String {
    path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default()
}

/// One type's resources held together.
struct Held {
    blobs: HashMap<ResourceId, Arc<[u8]>>,
    bytes: u64,
    /// When one of them was last asked for ([`Archive::clock`]).
    used: u64,
}

pub struct Archive {
    index: KFCFile,
    data: File,
    /// The resource file's name, and what it was when it was opened.
    data_name: String,
    data_stamp: Stamp,
    /// Chunk numbers in the order of their place in the stream.
    order: Vec<usize>,
    /// The last chunks read, the newest last.
    chunks: Vec<(usize, Arc<Vec<u8>>)>,
    /// Chunks that could not be read, and why: tried once, not again for each resource in them.
    bad: HashMap<usize, String>,
    held: HashMap<u32, Held>,
    /// Types that are too large to be held.
    too_large: HashSet<u32>,
    clock: u64,
    held_bytes: u64,
    /// [`HELD_MAX`] (a test's own is smaller).
    pub(super) held_max: u64,
    /// Bytes read from the resource file.
    read_bytes: u64,
}

impl Archive {
    pub fn open(files: &Files) -> Result<Self, String> {
        let (index_name, data_name) = (file_name(&files.index), file_name(&files.resources));
        let unread = |e: &dyn std::fmt::Display| format!("{index_name} could not be read: {e}");
        let before = stamp(std::fs::metadata(&files.index)).map_err(|e| unread(&e))?;
        if before.0 > INDEX_MAX {
            return Err(unread(&"it is larger than any the game has"));
        }
        let index = KFCFile::from_path(&files.index, false).map_err(|e| unread(&e))?;
        if index.resources().len() > RESOURCES_MAX || !index.bundles_in_range() {
            return Err(format!("{index_name} is damaged: its lists of resources do not fit it"));
        }
        let unopened = |e: std::io::Error| format!("{data_name} could not be opened: {e}");
        let data = File::open(&files.resources).map_err(unopened)?;
        let data_stamp = stamp(data.metadata()).map_err(unopened)?;
        // the pair as one: the index is still the one that was read, and the resource file holds all it lists
        if stamp(std::fs::metadata(&files.index)).ok() != Some(before) {
            return Err(changed(&index_name));
        }
        let end = index.resource_chunks().iter().map(|c| c.offset.saturating_add(c.compressed_size)).max().unwrap_or(0);
        if end > data_stamp.0 {
            return Err(format!(
                "{data_name} is shorter than {index_name} says: an update, a copy or another loader's change that is not finished"
            ));
        }
        let mut order: Vec<usize> = (0..index.resource_chunks().len()).collect();
        order.retain(|&i| index.resource_chunks()[i].uncompressed_size != 0);
        order.sort_by_key(|&i| index.resource_chunks()[i].uncompressed_offset);
        Ok(Self {
            index,
            data,
            data_name,
            data_stamp,
            order,
            chunks: Vec::new(),
            bad: HashMap::new(),
            held: HashMap::new(),
            too_large: HashSet::new(),
            clock: 0,
            held_bytes: 0,
            held_max: HELD_MAX,
            read_bytes: 0,
        })
    }

    /// The layout hash of every type the archive has resources of: the executable the archive was made for has the same.
    pub fn layouts(&self) -> impl Iterator<Item = (u32, u32)> {
        let bundles = self.index.resource_bundles();
        bundles.keys().iter().copied().zip(bundles.values().iter().map(|b| b.internal_hash))
    }

    /// Every resource of a type, in the archive's order.
    pub fn of_type(&self, type_hash: u32) -> Vec<ResourceId> {
        self.index.resources_by_type(type_hash).copied().collect()
    }

    pub fn has(&self, id: &ResourceId) -> bool {
        self.index.resources().get(id).is_some()
    }

    /// Bytes held for later reads.
    pub fn held_bytes(&self) -> u64 {
        self.held_bytes
    }

    /// Bytes read from the resource file so far.
    pub fn read_bytes(&self) -> u64 {
        self.read_bytes
    }

    fn chunk(&mut self, number: usize) -> Result<Arc<Vec<u8>>, String> {
        if let Some(at) = self.chunks.iter().position(|(n, _)| *n == number) {
            let hit = self.chunks.remove(at);
            let data = hit.1.clone();
            self.chunks.push(hit);
            return Ok(data);
        }
        if let Some(why) = self.bad.get(&number) {
            return Err(why.clone());
        }
        let read = self.read_chunk(number);
        match &read {
            Ok(data) => self.chunks.push((number, data.clone())),
            Err(why) => {
                self.bad.insert(number, why.clone());
            }
        }
        read
    }

    fn read_chunk(&mut self, number: usize) -> Result<Arc<Vec<u8>>, String> {
        let chunk = self.index.resource_chunks()[number].clone();
        let bad = |why: &dyn std::fmt::Display| format!("chunk {number} of the game's resources: {why}");
        if chunk.compressed_size > PIECE_MAX || chunk.uncompressed_size > PIECE_MAX {
            return Err(bad(&"larger than any the game writes"));
        }
        let mut packed = vec![0; chunk.compressed_size as usize];
        self.data.seek(SeekFrom::Start(chunk.offset)).map_err(|e| bad(&e))?;
        self.data.read_exact(&mut packed).map_err(|e| bad(&e))?;
        self.read_bytes += chunk.compressed_size;
        if stamp(self.data.metadata()).ok() != Some(self.data_stamp) {
            return Err(changed(&self.data_name));
        }
        // the oldest goes before the new one is made: the cache never holds more than CHUNKS_KEPT
        if self.chunks.len() >= CHUNKS_KEPT {
            self.chunks.remove(0);
        }
        let data = zstd::bulk::decompress(&packed, chunk.uncompressed_size as usize).map_err(|e| bad(&e))?;
        if data.len() as u64 != chunk.uncompressed_size {
            return Err(bad(&"shorter than the index says"));
        }
        Ok(Arc::new(data))
    }

    /// Bytes [offset, offset + size) of the decompressed resource stream.
    fn stream(&mut self, offset: u64, size: u64) -> Result<Vec<u8>, String> {
        let outside = || "a resource lies outside the game's resource stream".to_string();
        if size > PIECE_MAX {
            return Err(outside());
        }
        let end = offset.checked_add(size).ok_or_else(outside)?;
        let chunks = self.index.resource_chunks();
        let mut next = self.order.partition_point(|&i| chunks[i].uncompressed_offset <= offset).saturating_sub(1);
        let mut out = Vec::with_capacity(size as usize);
        let mut at = offset;
        while at < end {
            let number = *self.order.get(next).ok_or_else(outside)?;
            let start = self.index.resource_chunks()[number].uncompressed_offset;
            let data = self.chunk(number)?;
            let from = at.checked_sub(start).filter(|&f| f < data.len() as u64).ok_or_else(outside)? as usize;
            let take = ((end - at) as usize).min(data.len() - from);
            out.extend_from_slice(&data[from..from + take]);
            at += take as u64;
            next += 1;
        }
        Ok(out)
    }

    /// Where a resource lies in the stream, and how long it is.
    fn place(&self, id: &ResourceId) -> Result<(u64, u64), String> {
        self.index
            .resources()
            .get(id)
            .map(|entry| (entry.offset, entry.size))
            .ok_or_else(|| "the game's index has no such resource".to_string())
    }

    /// `ids` in the order of their bytes, so that each chunk is decompressed once.
    pub fn in_stream_order(&self, ids: &mut [ResourceId]) {
        ids.sort_by_key(|id| self.place(id).map_or(u64::MAX, |p| p.0));
    }

    /// One resource's bytes, not held for later.
    pub fn read_once(&mut self, id: &ResourceId) -> Result<Vec<u8>, String> {
        let (offset, size) = self.place(id)?;
        self.stream(offset, size)
    }

    /// Every resource of a type together, those used longest ago let go for them.
    fn hold(&mut self, type_hash: u32) {
        let mut ids = self.of_type(type_hash);
        let total: u64 = ids.iter().filter_map(|i| self.place(i).ok()).map(|p| p.1).sum();
        if total > TYPE_MAX {
            self.too_large.insert(type_hash);
            return;
        }
        while self.held_bytes + total > self.held_max {
            let Some(oldest) = self.held.iter().min_by_key(|(_, h)| h.used).map(|(&t, _)| t) else { break };
            self.held_bytes -= self.held.remove(&oldest).map_or(0, |h| h.bytes);
        }
        self.in_stream_order(&mut ids);
        let mut held = Held { blobs: HashMap::with_capacity(ids.len()), bytes: 0, used: self.clock };
        for id in ids {
            // a resource that cannot be read is left out: its own read says why
            if let Ok(bytes) = self.read_once(&id) {
                held.bytes += bytes.len() as u64;
                held.blobs.insert(id, bytes.into());
            }
        }
        self.held_bytes += held.bytes;
        self.held.insert(type_hash, held);
    }

    /// One resource's bytes; its type's are held together from then on.
    pub fn read(&mut self, id: &ResourceId) -> Result<Arc<[u8]>, String> {
        let type_hash = id.type_hash();
        self.clock += 1;
        if !self.held.contains_key(&type_hash) && !self.too_large.contains(&type_hash) {
            self.hold(type_hash);
        }
        if let Some(held) = self.held.get_mut(&type_hash) {
            held.used = self.clock;
            if let Some(hit) = held.blobs.get(id) {
                return Ok(hit.clone());
            }
        }
        Ok(self.read_once(id)?.into())
    }
}

fn changed(name: &str) -> String {
    format!("{name} changed while it was read: another loader or an update is at work on the game's files")
}
