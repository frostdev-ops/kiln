// SPDX-License-Identifier: GPL-3.0-or-later
//! The snapshot's four kinds (tools/bootsnap/bootdata/kinds.py): what each entry is named, which resource backs it and
//! where its value sits. The first of two equal names in the archive's order is the one there is; an entry without a
//! name is none. A kind whose type or member the game no longer has is empty.

use std::collections::{BTreeMap, HashMap, HashSet};

use kfc::guid::ResourceId;

use super::archive::Archive;
use super::walk::{self, Graph, What};

pub const ITEM: &str = "keen::ItemInfo";
pub const TEMPLATE: &str = "keen::ecs::TemplateResource";
const SKILL_TREE: &str = "keen::SkillTreeResource";
const SKILL_NODE: &str = "keen::SkillTreeNode";
const TERRAFORMING: &str = "keen::TerraformingEfficiencyRegistryResource";

/// Types whose values the snapshot does not store (bulk asset data): listed by name, never read as data.
pub const VALUES_NOT_STORED: [&str; 6] = [
    "keen::JointAnimation",
    "keen::RootMotionAnimation",
    "keen::SceneEntityChunkResource",
    "keen::RenderModel",
    "keen::RenderModelChunkModelResource",
    "keen::VfxResource",
];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Which {
    Items = 0,
    Templates = 1,
    Skills = 2,
    Materials = 3,
}

/// One entry: the resource, where in it the value starts and the type it is read as.
#[derive(Debug, Clone, Copy)]
pub struct Row {
    pub id: ResourceId,
    pub at: i64,
    pub ty: usize,
}

/// A kind's entries by name (byte order).
pub type Kind = BTreeMap<String, Row>;

/// FNV-1a of a qualified type name: the archive's type hash.
pub fn fnv1a32(text: &str) -> u32 {
    text.bytes().fold(0x811c_9dc5, |h, c| (h ^ u32::from(c)).wrapping_mul(0x0100_0193))
}

/// "Block_T2_Stone_Rough" -> "StoneRough", "Build_TerrainMaterial_Sand" -> "TerrainSand" (catalog extract.rs).
pub fn material_name(item: &str) -> Option<String> {
    let s = item.trim_start_matches('_');
    let (prefix, rest) = if let Some(rest) = s.strip_prefix("Build_TerrainMaterial_") {
        ("Terrain", rest)
    } else {
        ("", s.strip_prefix("Block_")?)
    };
    let mut out = prefix.to_string();
    for token in rest.split('_') {
        let tier = token.len() >= 2 && token.starts_with('T') && token[1..].bytes().all(|c| c.is_ascii_digit());
        let upper = token.to_ascii_uppercase();
        if token.is_empty() || tier || upper == "CRAFTING" || upper == "REWARD" {
            continue;
        }
        let mut chars = token.chars();
        if let Some(first) = chars.next() {
            out.push(first.to_ascii_uppercase());
            out.push_str(chars.as_str());
        }
    }
    Some(out)
}

/// The offset of a root struct's name string: its BlobString member debugName, else name.
pub fn name_member(graph: &Graph, ty: usize) -> Option<i64> {
    let root = graph.resolved(Some(ty)).filter(|&r| graph.ty(r).kind == walk::K_STRUCT)?;
    ["debugName", "name"].into_iter().find_map(|member| {
        let field = graph.field(root, member)?;
        let ft = graph.resolved(graph.get(field.ty))?;
        (graph.ty(ft).kind == walk::K_BLOBSTRING).then_some(i64::from(field.offset))
    })
}

/// Why a kind has no entries: the rule needs what the game does not have, or its bytes could not be read.
pub enum Failed {
    Rule(String),
    Read(String),
}

impl From<String> for Failed {
    fn from(why: String) -> Self {
        Self::Read(why)
    }
}

struct Source<'a> {
    graph: &'a Graph,
    archive: &'a mut Archive,
}

impl Source<'_> {
    fn need(&self, name: &str) -> Result<usize, Failed> {
        self.graph.named(name).ok_or_else(|| Failed::Rule(format!("{name} is not in the game's reflection")))
    }

    fn field(&self, ty: usize, name: &str) -> Result<walk::Field, Failed> {
        self.graph
            .field(ty, name)
            .ok_or_else(|| Failed::Rule(format!("{} has no member {name}", self.graph.ty(ty).name)))
    }

    /// Offset and type of a member path ("equipment.voxelData.placeVoxelMaterial").
    fn path(&self, mut ty: usize, dotted: &str) -> Result<(i64, usize), Failed> {
        let mut offset = 0;
        for part in dotted.split('.') {
            let missing = || Failed::Rule(format!("{} has no member {part} ({dotted})", self.graph.ty(ty).name));
            let resolved = self.graph.resolved(Some(ty)).ok_or_else(missing)?;
            let field = self.graph.field(resolved, part).ok_or_else(missing)?;
            offset += i64::from(field.offset);
            ty = self.graph.get(field.ty).ok_or_else(missing)?;
        }
        Ok((offset, ty))
    }

    fn first_of(&mut self, name: &str) -> Result<ResourceId, Failed> {
        self.archive
            .of_type(fnv1a32(name))
            .first()
            .copied()
            .ok_or_else(|| Failed::Rule(format!("the archive has no {name}")))
    }

    /// The element type, data offset and count of a resource's BlobArray member.
    fn array(&self, owner: usize, member: &str, blob: &[u8]) -> Result<(usize, i64, u32), Failed> {
        let field = self.field(owner, member)?;
        let name = &self.graph.ty(owner).name;
        let element = self
            .graph
            .resolved(self.graph.get(field.ty))
            .and_then(|a| self.graph.resolved(self.graph.inner(a)))
            .ok_or_else(|| Failed::Rule(format!("{name}.{member} is not an array of a known type")))?;
        let at = i64::from(field.offset);
        match (walk::i32_at(blob, at), walk::u32_at(blob, at + 4)) {
            (Some(rel), Some(n)) if n <= 1_000_000 => Ok((element, at + i64::from(rel), if rel != 0 { n } else { 0 })),
            _ => Err(Failed::Rule(format!("{name}.{member} cannot be read"))),
        }
    }

    /// Items and templates: every resource of the type, named by a string member (templates: else by their GUID).
    fn named(&mut self, type_name: &str, member: &str, guid_names: bool) -> Result<Kind, Failed> {
        let ty = self.need(type_name)?;
        let at = i64::from(self.field(ty, member)?.offset);
        let mut kind = Kind::new();
        for id in self.archive.of_type(fnv1a32(type_name)) {
            let blob = self.archive.read(&id)?;
            let mut name = walk::blob_string(&blob, at).to_string();
            if name.is_empty() && guid_names {
                name = walk::guid_text(id.guid().data());
            }
            if !name.is_empty() {
                kind.entry(name).or_insert(Row { id, at: 0, ty });
            }
        }
        Ok(kind)
    }

    fn skills(&mut self) -> Result<Kind, Failed> {
        let node = self.need(SKILL_NODE)?;
        let tree = self.need(SKILL_TREE)?;
        let id = self.first_of(SKILL_TREE)?;
        let blob = self.archive.read(&id)?;
        let (_, data, count) = self.array(tree, "nodes", &blob)?;
        let id_at = i64::from(self.field(node, "id")?.offset);
        let stride = i64::from(self.graph.ty(node).size);
        let mut kind = Kind::new();
        for i in 0..count.min(100_000) {
            let at = data + i64::from(i) * stride;
            if let Some(number) = walk::u32_at(&blob, at + id_at) {
                kind.entry(format!("0x{number:08x}")).or_insert(Row { id, at, ty: node });
            }
        }
        Ok(kind)
    }

    fn materials(&mut self) -> Result<Kind, Failed> {
        let item = self.need(ITEM)?;
        let debug_name = i64::from(self.field(item, "debugName")?.offset);
        let (voxel_guid, _) = self.path(item, "equipment.voxelData.placeVoxelMaterial")?;
        let (voxel_id, _) = self.path(item, "equipment.voxelData.placeVoxelMaterialId")?;
        // the first item (part 0) that places each cell
        let mut placed: HashMap<i64, String> = HashMap::new();
        for id in self.archive.of_type(fnv1a32(ITEM)) {
            if id.part_index() != 0 {
                continue;
            }
            let blob = self.archive.read(&id)?;
            if !walk::bytes_at(&blob, voxel_guid, 16).is_some_and(|g| g.iter().any(|&x| x != 0)) {
                continue;
            }
            if let Some(cell) = walk::bytes_at(&blob, voxel_id, 1) {
                placed.entry(i64::from(cell[0])).or_insert_with(|| walk::blob_string(&blob, debug_name).into());
            }
        }
        let registry = self.need(TERRAFORMING)?;
        let id = self.first_of(TERRAFORMING)?;
        let blob = self.archive.read(&id)?;
        let mut kind = Kind::new();
        let mut taken = HashSet::new();
        for (array, member, base) in
            [("buildingConfigs", "buildingMaterial", 128), ("terrainConfigs", "terrainMaterial", 0)]
        {
            let (element, data, count) = self.array(registry, array, &blob)?;
            let field = self.field(element, member)?;
            let leaf = self
                .graph
                .leaf(self.graph.get(field.ty))
                .filter(|l| matches!(l.what, What::Int | What::Enum))
                .ok_or_else(|| Failed::Rule(format!("{}.{member} is not a number", self.graph.ty(element).name)))?;
            let stride = i64::from(self.graph.ty(element).size);
            for i in 0..count {
                let at = data + i64::from(i) * stride;
                let number = walk::bytes_at(&blob, at + i64::from(field.offset) + i64::from(leaf.offset), leaf.size)
                    .map_or(0, |raw| {
                        let mut wide = [0u8; 8];
                        wide[..raw.len()].copy_from_slice(raw);
                        u64::from_le_bytes(wide)
                    });
                let cell = i64::try_from(number).unwrap_or(i64::MAX).saturating_add(base);
                let name = placed
                    .get(&cell)
                    .filter(|item| !item.is_empty())
                    .and_then(|item| material_name(item))
                    .filter(|name| !name.is_empty() && !taken.contains(name))
                    .unwrap_or_else(|| format!("Cell{cell}"));
                taken.insert(name.clone());
                kind.entry(name).or_insert(Row { id, at, ty: element });
            }
        }
        Ok(kind)
    }
}

pub fn build(which: Which, graph: &Graph, archive: &mut Archive) -> Result<Kind, Failed> {
    let mut source = Source { graph, archive };
    match which {
        Which::Items => source.named(ITEM, "debugName", false),
        Which::Templates => source.named(TEMPLATE, "name", true),
        Which::Skills => source.skills(),
        Which::Materials => source.materials(),
    }
}
