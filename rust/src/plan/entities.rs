//! A domain catalog binds one operation to one root and its same-partition references.
use super::{Catalog, Check, Kind, Row, Shape, Value, valid_id};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};

#[derive(Deserialize, Serialize, PartialEq)]
#[serde(deny_unknown_fields)]
pub(super) struct Entity {
    pub(super) id: String,
    pub(super) revision: u64,
    pub(super) fields: Shape,
    identity: String,
    partition: String,
}

#[derive(Deserialize, Serialize, PartialEq)]
#[serde(deny_unknown_fields)]
struct Reference {
    field: String,
    target: String,
    revision: u64,
}

#[derive(Deserialize, Serialize, PartialEq)]
#[serde(deny_unknown_fields)]
pub(super) struct Domain {
    pub(super) entities: Vec<Entity>,
    references: Vec<Reference>,
}

#[derive(PartialEq)]
pub(super) struct Prepared {
    pub(super) domain: Domain,
    identity: usize,
    partition: usize,
    links: Vec<usize>,
}

#[derive(Serialize)]
pub(super) struct Address<'a> {
    entity: &'a str,
    revision: u64,
    partition: &'a str,
    id: &'a str,
}

fn selector(shape: &Shape, field: &str) -> Check<usize> {
    let (index, kind) = shape.resolve(field)?;
    if kind != Kind::Text {
        return Err(format!("'{field}': entity selector requires text"));
    }
    Ok(index)
}

impl Entity {
    pub(super) fn selectors(&self, enums: &Catalog) -> Check<(usize, usize)> {
        self.fields.validate(enums, false)?;
        let identity = selector(&self.fields, &self.identity)?;
        let partition = selector(&self.fields, &self.partition)?;
        if identity == partition {
            return Err(format!("{}: identity and partition must differ", self.id));
        }

        Ok((identity, partition))
    }
}

impl Domain {
    /// Include referenced shapes when checking whether retained rows are compatible.
    pub(super) fn kinds(&self) -> impl Iterator<Item = &Kind> {
        self.entities
            .iter()
            .flat_map(|entity| entity.fields.0.iter().map(|(_, k)| k))
    }

    pub(super) fn contains(&self, id: &str, revision: u64) -> bool {
        self.entities
            .iter()
            .any(|e| e.id == id && e.revision == revision)
    }

    /// Resolve selectors and reference slots against one canonical catalog.
    /// A link binds the target definition and revision without fetching a row.
    pub(super) fn prepare(self, root: &str, enums: &Catalog) -> Check<(Shape, Prepared)> {
        let mut catalog = BTreeMap::new();
        let mut previous = "";
        for entity in &self.entities {
            if entity.id.as_str() <= previous
                || entity.revision == 0
                || entity.revision > (1 << 53) - 1
            {
                return Err(format!(
                    "invalid, unordered or duplicate entity '{}'",
                    entity.id
                ));
            }
            previous = &entity.id;
            let (identity, partition) = entity.selectors(enums)?;
            catalog.insert(entity.id.as_str(), (entity, identity, partition));
        }
        let &(entity, identity, partition) = catalog
            .get(root)
            .ok_or_else(|| format!("unknown root entity '{root}'"))?;
        let mut used = BTreeSet::from([root]);
        let mut links = Vec::with_capacity(self.references.len());
        let mut previous = "";
        for link in &self.references {
            let index = selector(&entity.fields, &link.field)?;
            if link.field.as_str() <= previous || index == partition {
                return Err(format!(
                    "invalid, unordered or duplicate reference '{}'",
                    link.field
                ));
            }
            previous = &link.field;
            if catalog
                .get(link.target.as_str())
                .is_none_or(|(e, _, _)| e.revision != link.revision)
            {
                return Err(format!(
                    "{}: unresolved reference '{}@{}'",
                    link.field, link.target, link.revision
                ));
            }
            used.insert(&link.target);
            links.push(index);
        }
        if catalog.len() != used.len() {
            return Err("unreferenced entity in catalog".into());
        }
        Ok((
            entity.fields.clone(),
            Prepared {
                domain: self,
                identity,
                partition,
                links,
            },
        ))
    }
}

fn text(row: &Row, slot: usize) -> &str {
    let Value::Text(value) = &row[slot] else {
        unreachable!("typed entity selector")
    };
    value
}

impl Prepared {
    #[cfg(feature = "databases")]
    pub(super) fn key<'a>(&self, row: &'a Row) -> (&'a str, &'a str) {
        (text(row, self.partition), text(row, self.identity))
    }
    pub(super) fn is_key(&self, slot: usize) -> bool {
        slot == self.identity || slot == self.partition
    }
    pub(super) fn valid(&self, row: &Row, key: fn(&str) -> bool) -> bool {
        key(text(row, self.identity))
            && valid_id(text(row, self.partition))
            && self.links.iter().all(|&slot| key(text(row, slot)))
    }
    /// Only the identity may be vacant. Other references still need valid local IDs.
    pub(super) fn initializer_slot(&self, row: &Row, partition: &str) -> Check<usize> {
        if !text(row, self.identity).is_empty()
            || text(row, self.partition) != partition
            || self
                .links
                .iter()
                .any(|&slot| slot != self.identity && !valid_id(text(row, slot)))
        {
            return Err("invalid initializer key, partition or reference".into());
        }
        Ok(self.identity)
    }
    pub(super) fn seed_partition(&self, row: &Row, id: &str) -> Check<String> {
        if !self.valid(row, valid_id) || text(row, self.identity) != id {
            return Err(format!("seed '{id}': invalid entity key or reference"));
        }
        Ok(text(row, self.partition).to_owned())
    }
    /// Project same-partition addresses from the decision's resulting row.
    /// Consumers must still establish whether each target exists.
    pub(super) fn addresses<'a>(&'a self, row: &'a Row) -> BTreeMap<&'a str, Address<'a>> {
        let partition = text(row, self.partition);
        self.domain
            .references
            .iter()
            .zip(&self.links)
            .map(|(link, &index)| {
                (
                    link.field.as_str(),
                    Address {
                        entity: &link.target,
                        revision: link.revision,
                        partition,
                        id: text(row, index),
                    },
                )
            })
            .collect()
    }
}
