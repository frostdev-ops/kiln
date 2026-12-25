// SPDX-License-Identifier: GPL-3.0-or-later
//! The game's data as it shipped, read only: the index and the resource stream of `<stem>.kfc`, or of the `.kfc.bak`
//! pair when another loader patched the files (the rule of tools/bootsnap/bootdata/snapshot.py `archive_files`). Nothing
//! is written, locked or created, and no handle refuses another process its writes.
//!
//! Memory is bounded: a type's resources are held together once one of them is asked for, up to [`HELD_MAX`] in all
//! (a mod reads items one by one in any order, and a chunk of the stream is 8 MiB); beyond that each is read from a
//! cache of [`CHUNKS_KEPT`] chunks.

use std::collections::{HashMap, HashSet};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::Arc;

use kfc::container::KFCFile;
use kfc::guid::ResourceId;

/// Bytes of one type's resources held at most.
const TYPE_MAX: u64 = 96 << 20;
/// Bytes of held resources at most, all types together.
const HELD_MAX: u64 = 160 << 20;
/// Decompressed chunks kept for reads of what is not held.
const CHUNKS_KEPT: usize = 3;
/// One chunk, packed or unpacked, and one resource (the game's chunks are 8 MiB, its resource sizes 24 bits).
const PIECE_MAX: u64 = 64 << 20;
const RESOURCES_MAX: usize = 250_000;

/// The files that hold the game's data as it shipped, and which pair they are.
pub struct Files {
    pub index: PathBuf,
    pub resources: PathBuf,
    pub which: &'static str,
}

/// snapshot.py `archive_files`: the backup another loader kept before its first patch, when it is of the installed
/// build (its version string is the live one's), else the installed pair.
pub fn files(game: &Path, stem: &str) -> Files {
    let plain = game.join(format!("{stem}.kfc"));
    let resources = game.join(format!("{stem}.kfc_resources"));
    let backup = game.join(format!("{stem}.kfc.bak"));
    if backup.is_file() {
        let same = match (KFCFile::get_version_tag(&backup), KFCFile::get_version_tag(&plain)) {
            (Ok(kept), Ok(live)) => kept == live,
            _ => false,
        };
        if same {
            let kept = game.join(format!("{stem}.kfc_resources.bak"));
            return if kept.is_file() {
                Files { index: backup, resources: kept, which: "the originals another loader kept (.kfc.bak)" }
            } else {
                Files { index: backup, resources, which: "the original index another loader kept (.kfc.bak)" }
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

pub struct Archive {
    index: KFCFile,
    data: File,
    /// Chunk numbers in the order of their place in the stream.
    order: Vec<usize>,
    /// The last chunks read, the newest last.
    chunks: Vec<(usize, Arc<Vec<u8>>)>,
    held: HashMap<ResourceId, Arc<[u8]>>,
    /// Types that were held, or are too large to be.
    seen: HashSet<u32>,
    held_bytes: u64,
    /// Bytes read from the resource file.
    read_bytes: u64,
}

impl Archive {
    pub fn open(files: &Files) -> Result<Self, String> {
        let name = |p: &Path| p.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
        let index = KFCFile::from_path(&files.index, false)
            .map_err(|e| format!("{} could not be read: {e}", name(&files.index)))?;
        if index.resources().len() > RESOURCES_MAX || !index.bundles_in_range() {
            return Err(format!("{} is damaged: its lists of resources do not fit it", name(&files.index)));
        }
        let data = File::open(&files.resources)
            .map_err(|e| format!("{} could not be opened: {e}", name(&files.resources)))?;
        let mut order: Vec<usize> = (0..index.resource_chunks().len()).collect();
        order.retain(|&i| index.resource_chunks()[i].uncompressed_size != 0);
        order.sort_by_key(|&i| index.resource_chunks()[i].uncompressed_offset);
        Ok(Self {
            index,
            data,
            order,
            chunks: Vec::new(),
            held: HashMap::new(),
            seen: HashSet::new(),
            held_bytes: 0,
            read_bytes: 0,
        })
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
        let chunk = self.index.resource_chunks()[number].clone();
        let bad = |why: &dyn std::fmt::Display| format!("chunk {number} of the game's resources: {why}");
        if chunk.compressed_size > PIECE_MAX || chunk.uncompressed_size > PIECE_MAX {
            return Err(bad(&"larger than any the game writes"));
        }
        let mut packed = vec![0; chunk.compressed_size as usize];
        self.data.seek(SeekFrom::Start(chunk.offset)).map_err(|e| bad(&e))?;
        self.data.read_exact(&mut packed).map_err(|e| bad(&e))?;
        self.read_bytes += chunk.compressed_size;
        // the oldest goes before the new one is made: the cache never holds more than CHUNKS_KEPT
        if self.chunks.len() >= CHUNKS_KEPT {
            self.chunks.remove(0);
        }
        let data = zstd::bulk::decompress(&packed, chunk.uncompressed_size as usize).map_err(|e| bad(&e))?;
        if data.len() as u64 != chunk.uncompressed_size {
            return Err(bad(&"shorter than the index says"));
        }
        let data = Arc::new(data);
        self.chunks.push((number, data.clone()));
        Ok(data)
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

    /// One resource's bytes; its type's are held together while the budget lasts.
    pub fn read(&mut self, id: &ResourceId) -> Result<Arc<[u8]>, String> {
        if let Some(hit) = self.held.get(id) {
            return Ok(hit.clone());
        }
        if self.seen.insert(id.type_hash()) {
            let mut ids = self.of_type(id.type_hash());
            let total: u64 = ids.iter().filter_map(|i| self.place(i).ok()).map(|p| p.1).sum();
            if total <= TYPE_MAX && self.held_bytes + total <= HELD_MAX {
                self.in_stream_order(&mut ids);
                for other in ids {
                    // a resource that cannot be read is left out: its own read says why
                    if let Ok(bytes) = self.read_once(&other) {
                        self.held_bytes += bytes.len() as u64;
                        self.held.insert(other, bytes.into());
                    }
                }
                if let Some(hit) = self.held.get(id) {
                    return Ok(hit.clone());
                }
            }
        }
        Ok(self.read_once(id)?.into())
    }
}
