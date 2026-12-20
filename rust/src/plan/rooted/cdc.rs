//! Match every graph input to one qualified provider. No driver sessions
//! or resource URLs are needed to reject a partial or incompatible binding.
use super::{Check, Kind, MaintenancePlan, backfill, valid_id};
use crate::plan::{
    query::sql::rooted,
    runtime::{NativeFeed, SourceSettlement},
};
use std::collections::BTreeSet;

pub(crate) const MAX_ROWS: usize = super::migration::ROWS;

pub(crate) struct Feed {
    pub input: String,
    pub domain: String,
    pub table: String,
    pub adapter: Adapter,
}

pub(crate) enum Adapter {
    Pgoutput {
        publication: String,
        slot: String,
        scan: String,
        // Logical field, physical column, expected PostgreSQL type OID.
        fields: Vec<(String, String, u32)>,
    },
    #[cfg(feature = "mongodb")]
    Mongo(Vec<(String, String)>),
}

impl SourceSettlement {
    pub(crate) fn required(&self, name: &str) -> bool {
        match self {
            Self::Explicit => true,
            Self::Cursor => false,
            Self::Selected(names) => names.iter().any(|n| n == name),
        }
    }
}

impl MaintenancePlan {
    pub(crate) fn feeds(
        &self,
        bindings: Vec<NativeFeed>,
        settlement: &SourceSettlement,
        destination: &str,
    ) -> Check<Vec<Feed>> {
        let plan = self.program();
        let mut inputs = plan.inputs();
        if let SourceSettlement::Selected(names) = settlement
            && (names.is_empty()
                || names.iter().collect::<BTreeSet<_>>().len() != names.len()
                || names.iter().any(|n| !inputs.contains_key(n.as_str())))
        {
            return Err("expected distinct known settlement inputs".into());
        }
        let mut slots = BTreeSet::new();
        let mut resources = BTreeSet::new();
        // The publication resource is always PostgreSQL.
        let mut providers = std::collections::BTreeMap::from([(destination.to_owned(), true)]);
        let mut publications = BTreeSet::new();
        let mut feeds = Vec::new();
        for binding in bindings {
            let (table, pg) = match binding {
                NativeFeed::Pgoutput(t, publication, slot) => (t, Some((publication, slot))),
                NativeFeed::Mongo(t) => (t, None),
            };
            let name = &table.input;
            let input = inputs
                .remove(name.as_str())
                .ok_or_else(|| format!("duplicate or unknown feed {name}"))?;
            if !input.nullable.is_empty()
                || !valid_id(&table.domain)
                || table.domain.len() > 128
                || !resources.insert((table.domain.clone(), table.table.clone()))
            {
                return Err(format!("invalid or duplicate native source {name}"));
            }
            if providers
                .insert(table.domain.clone(), pg.is_some())
                .is_some_and(|prior| prior != pg.is_some())
            {
                return Err(format!("mixed native providers for {}", table.domain));
            }
            if settlement.required(name) != pg.is_some() {
                return Err(format!("incompatible settlement for {name}"));
            }
            let adapter = if let Some((publication, slot)) = pg {
                for id in [&publication, &slot] {
                    if id.is_empty()
                        || id.len() > 63
                        || !id
                            .bytes()
                            .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'_')
                    {
                        return Err(format!("invalid replication identifier for {name}"));
                    }
                }
                if !slots.insert((table.domain.clone(), slot.clone())) {
                    return Err("duplicate replication slot".into());
                }
                if !publications.insert((table.domain.clone(), publication.clone())) {
                    return Err("duplicate single-table publication".into());
                }
                let (_, query, names) = rooted::acquisition_columns(&table, input, None)?;
                let scan = backfill::bounded(query, &["limit"])?;
                let fields = input
                    .fields
                    .0
                    .iter()
                    .zip(names)
                    .map(|((field, kind), physical)| {
                        let oid = match kind {
                            Kind::Text => 25,
                            Kind::Integer => 20,
                            Kind::Flag => 16,
                            _ => return Err(format!("unsupported native field {field}")),
                        };
                        Ok((field.clone(), physical, oid))
                    })
                    .collect::<Check<_>>()?;
                Adapter::Pgoutput {
                    publication,
                    slot,
                    scan,
                    fields,
                }
            } else {
                #[cfg(not(feature = "mongodb"))]
                return Err("native MongoDB feeds require the mongodb feature".into());
                #[cfg(feature = "mongodb")]
                Adapter::Mongo(backfill::document_fields(&table, input)?)
            };
            feeds.push(Feed {
                input: table.input,
                domain: table.domain,
                table: table.table,
                adapter,
            });
        }
        if let Some(name) = inputs.keys().next() {
            return Err(format!("missing native feed {name}"));
        }
        Ok(feeds)
    }
}
