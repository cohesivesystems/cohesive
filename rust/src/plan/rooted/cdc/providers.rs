//! Offline preparation for built-in adapters. Each driver gets the same
//! column layout used by backfill. Only this registry selects built-ins.
use super::super::{Kind, backfill};
use super::{ChangeFeedCatalog, Check, FeedMapping, rooted};
use crate::plan::runtime::{LogicalReplication, PGOUTPUT_PROFILE};

impl ChangeFeedCatalog {
    /// Register the providers compiled into this host. An embedding host can
    /// extend the result or start with an empty catalog to restrict access.
    /// # Errors
    /// Rejects conflicting or malformed generated profiles.
    pub fn builtins() -> Check<Self> {
        let mut catalog = Self::empty()?;
        catalog.register(PGOUTPUT_PROFILE, Pgoutput::prepare)?;
        #[cfg(feature = "mongodb")]
        catalog.register(crate::plan::runtime::MONGO_PROFILE, |mapping, settings| {
            Mongo::prepare(mapping, settings).map(Mongo::reader)
        })?;
        Ok(catalog)
    }
}

pub(crate) struct Pgoutput {
    pub publication: String,
    pub slot: String,
    pub scan: String,
    pub fields: Vec<(String, String, u32)>,
}

impl Pgoutput {
    fn prepare(mapping: &mut FeedMapping<'_>, settings: LogicalReplication) -> Check<Self> {
        let LogicalReplication { publication, slot } = settings;
        for (kind, id) in [("publication", &publication), ("slot", &slot)] {
            if id.is_empty()
                || id.len() > 63
                || !id
                    .bytes()
                    .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'_')
            {
                return Err(format!(
                    "invalid replication identifier for {}",
                    mapping.table.input
                ));
            }
            mapping.claim(kind, id)?;
        }
        let (_, query, names) = rooted::acquisition_columns(mapping.table, mapping.input, None)?;
        let scan = backfill::bounded(query, &["limit"])?;
        let fields = mapping
            .input
            .fields
            .0
            .iter()
            .zip(names)
            .map(|((field, kind), physical)| {
                let oid = match kind {
                    Kind::Text => 25,
                    Kind::Integer => 20,
                    Kind::Flag => 16,
                    _ => return Err(format!("unsupported pgoutput field {field}")),
                };
                Ok((field.clone(), physical, oid))
            })
            .collect::<Check<_>>()?;
        Ok(Self {
            publication,
            slot,
            scan,
            fields,
        })
    }
}

#[cfg(feature = "mongodb")]
pub(crate) struct Mongo(pub Vec<(String, String)>);

#[cfg(feature = "mongodb")]
impl Mongo {
    fn prepare(mapping: &mut FeedMapping<'_>, settings: crate::plan::Object) -> Check<Self> {
        if !settings.is_empty() {
            return Err("MongoDB stream takes no settings".into());
        }
        Ok(Self(backfill::document_fields(
            mapping.table,
            mapping.input,
        )?))
    }
}
