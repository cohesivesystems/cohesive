//! Wire kinds, catalogs and the slot layout shared by every evaluator.
use super::Check;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

// The generated codec owns field order and variant tags. Admission and
// execution still resolve names and enforce the portable profile here.
pub(crate) use super::codec::{EnumSchema, Kind, Shape, Target};

/// Lean fields ending in `?` use omission for absence. When present, the
/// member must decode as the payload itself, so explicit null is invalid.
pub(super) fn present<'de, T: Deserialize<'de>, D: serde::Deserializer<'de>>(
    decoder: D,
) -> Result<Option<T>, D::Error> {
    T::deserialize(decoder).map(Some)
}

impl EnumSchema {
    pub(super) fn wire(&self, key: &str) -> Check<&str> {
        self.cases
            .iter()
            .find(|(k, _)| k == key)
            .map(|(_, wire)| wire.as_str())
            .ok_or_else(|| format!("unknown case '{}.{key}'", self.id))
    }
}

pub(super) type Catalog = BTreeMap<String, EnumSchema>;

pub(super) fn catalog(version: u32, schemas: Vec<EnumSchema>) -> Check<Catalog> {
    match version {
        1 if schemas.is_empty() => return Ok(Catalog::new()),
        2 if !schemas.is_empty() => (),
        3..=7 => (),
        1 | 2 => {
            return Err(format!(
                "incompatible enum catalog for IR version {version}"
            ));
        }
        _ => return Err(format!("unsupported IR version {version}")),
    }
    enum_catalog(schemas)
}

pub(super) fn enum_catalog(schemas: Vec<EnumSchema>) -> Check<Catalog> {
    let mut enums = Catalog::new();
    for schema in schemas {
        let id = &schema.id;
        if id.is_empty()
            || schema.revision == 0
            || schema.cases.is_empty()
            || enums.contains_key(id)
        {
            return Err(format!("invalid or duplicate enum '{id}'"));
        }
        let mut keys = std::collections::BTreeSet::new();
        let mut tokens = std::collections::BTreeSet::new();
        for (key, wire) in &schema.cases {
            if key.is_empty() || wire.is_empty() || !keys.insert(key) || !tokens.insert(wire) {
                return Err(format!("invalid or duplicate case in enum '{id}'"));
            }
        }
        enums.insert(id.clone(), schema);
    }
    Ok(enums)
}

#[derive(Clone, Debug, PartialEq, Eq, Hash, Deserialize, Serialize)]
#[serde(untagged)]
pub(crate) enum Value {
    Flag(bool),
    Integer(i64),
    Text(String),
    #[serde(skip)]
    Records(Vec<Row>),
    #[serde(skip)]
    Object(Row),
    #[serde(skip)]
    Absent,
    #[serde(skip)]
    Invalid, // Only used during structural validation, never in an admitted row.
}
impl Value {
    pub(super) fn kind(&self) -> Check<Kind> {
        Ok(match self {
            Self::Flag(_) => Kind::Flag,
            Self::Integer(_) => Kind::Integer,
            Self::Text(_) => Kind::Text,
            _ => return Err("expected scalar".into()),
        })
    }
}

pub(crate) type Object = serde_json::Map<String, serde_json::Value>;
/// Positional values owned by one shape. Never carry slot numbers across revisions.
pub(crate) type Row = Vec<Value>;

/// Shape capabilities are local to the boundary admitting the layout.
#[derive(Clone, Copy)]
pub(super) enum Layout {
    Flat,
    Command,
    #[cfg(feature = "databases")]
    Import,
}

impl Shape {
    pub(super) fn validate(&self, enums: &Catalog, allow_lists: bool) -> Check<()> {
        self.check_layout(
            enums,
            if allow_lists {
                Layout::Command
            } else {
                Layout::Flat
            },
        )
    }

    pub(super) fn check_layout(&self, enums: &Catalog, layout: Layout) -> Check<()> {
        for (i, (name, kind)) in self.0.iter().enumerate() {
            if let Kind::Enum(id) = kind
                && !enums.contains_key(id)
            {
                return Err(format!("{name}: unknown enum '{id}'"));
            }
            match (kind, layout) {
                (Kind::Collection(item), Layout::Command) => item.validate(enums, false)?,
                (Kind::Collection(_), _) => {
                    return Err(format!("{name}: collection outside root command (v3+)"));
                }
                #[cfg(feature = "databases")]
                (Kind::Object(child), Layout::Import) => child.check_layout(enums, layout)?,
                (Kind::Object(_) | Kind::Optional(_), _) => {
                    return Err(format!("{name}: unexpected record"));
                }
                _ => {}
            }
            if name.is_empty() || self.0[..i].iter().any(|(n, _)| n == name) {
                return Err(format!("empty or duplicate field '{name}'"));
            }
        }
        Ok(())
    }
    /// Resolve one direct name during plan preparation. Execution uses the
    /// returned index only with rows decoded against this same shape.
    pub(super) fn resolve(&self, name: &str) -> Check<(usize, Kind)> {
        self.0
            .iter()
            .enumerate()
            .find(|(_, (n, _))| n == name)
            .map(|(i, (_, k))| (i, k.clone()))
            .ok_or_else(|| format!("unknown field '{name}'"))
    }
    pub(super) fn read(&self, object: Object, enums: &Catalog) -> Check<Row> {
        self.decode(object, enums, None)
            .map_err(|issues| issues.first())
    }
    pub(crate) fn object<'a>(&'a self, row: &'a Row) -> BTreeMap<&'a str, &'a Value> {
        self.0
            .iter()
            .zip(row)
            .map(|((n, _), v)| (n.as_str(), v))
            .collect()
    }
}
pub(super) fn expect(actual: Kind, expected: Kind) -> Check<()> {
    if actual == expected {
        Ok(())
    } else {
        Err(format!("expected {expected:?}, got {actual:?}"))
    }
}

#[cfg(feature = "databases")]
impl Target {
    pub(crate) fn id(&self) -> &str {
        &self.id
    }
}

pub(super) fn check_target(target: &Target) -> Check<()> {
    if target.id.is_empty() || !(1..(1 << 53)).contains(&target.revision) {
        return Err(format!(
            "invalid identity '{}@{}'",
            target.id, target.revision
        ));
    }
    Ok(())
}

impl Kind {
    pub(super) fn scalar(&self) -> Check<()> {
        match self {
            Self::Object(_) | Self::Optional(_) | Self::Collection(_) => {
                Err("expected scalar".into())
            }
            _ => Ok(()),
        }
    }
}
