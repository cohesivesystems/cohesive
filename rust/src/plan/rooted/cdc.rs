//! Match every graph input to one qualified provider. No driver sessions
//! or resource URLs are needed to reject a partial or incompatible binding.
use super::{Check, Kind, MaintenancePlan, backfill, valid_id};
use crate::plan::{
    query::sql::rooted,
    runtime::{ChangeFeedBinding, ChangeFeedProvider, SourceSettlement},
};
use std::collections::BTreeSet;

pub(crate) const MAX_ROWS: usize = super::migration::ROWS;

/// One prepared binding. Provider cursors use the feed ID. Logical
/// changes and receipt obligations always refer to the mapped input.
pub(crate) struct Feed {
    pub id: String,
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
        bindings: Vec<ChangeFeedBinding>,
        settlement: &SourceSettlement,
        destination: &str,
    ) -> Check<Vec<Feed>> {
        let plan = self.program();
        let mut inputs = plan.inputs();
        if let SourceSettlement::Selected(names) = settlement
            && (names.is_empty()
                || !names.is_sorted_by(|a, b| a < b)
                || names.iter().any(|n| !inputs.contains_key(n.as_str())))
        {
            return Err("expected distinct known settlement inputs in canonical order".into());
        }
        // Lean canonicalizes declarations before fingerprinting. A reordered
        // artifact must never choose a different round-robin schedule.
        for pair in bindings.windows(2) {
            let (a, b) = (&pair[0], &pair[1]);
            if a.id == b.id {
                let input = |binding: &ChangeFeedBinding| match &binding.provider {
                    ChangeFeedProvider::Pgoutput(t, ..) | ChangeFeedProvider::Mongo(t) => {
                        t.input.clone()
                    }
                };
                return Err(format!(
                    "duplicate change feed ID {} for inputs {} and {}",
                    a.id,
                    input(a),
                    input(b)
                ));
            }
            if a.id > b.id {
                return Err("expected change feed IDs in canonical order".into());
            }
        }
        let mut slots = BTreeSet::new();
        let mut resources = BTreeSet::new();
        // The publication resource is always PostgreSQL.
        let mut postgres = BTreeSet::from([destination.to_owned()]);
        let mut mongo = BTreeSet::new();
        let mut publications = BTreeSet::new();
        let mut feeds = Vec::with_capacity(bindings.len());
        for ChangeFeedBinding { id, provider } in bindings {
            if !valid_id(&id) || id.len() > 128 {
                return Err("invalid change feed ID".into());
            }
            let (table, receipt) = match &provider {
                ChangeFeedProvider::Pgoutput(t, ..) => (t, true),
                ChangeFeedProvider::Mongo(t) => (t, false),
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
                return Err(format!("invalid or duplicate change source {name}"));
            }
            if settlement.required(name) != receipt {
                return Err(format!("incompatible settlement for {name}"));
            }
            let (table, adapter) = match provider {
                ChangeFeedProvider::Pgoutput(table, publication, slot) => {
                    if mongo.contains(&table.domain) {
                        return Err(format!("mixed feed providers for {}", table.domain));
                    }
                    postgres.insert(table.domain.clone());
                    for id in [&publication, &slot] {
                        if id.is_empty()
                            || id.len() > 63
                            || !id
                                .bytes()
                                .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'_')
                        {
                            return Err(format!(
                                "invalid replication identifier for {}",
                                table.input
                            ));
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
                                _ => return Err(format!("unsupported pgoutput field {field}")),
                            };
                            Ok((field.clone(), physical, oid))
                        })
                        .collect::<Check<_>>()?;
                    (
                        table,
                        Adapter::Pgoutput {
                            publication,
                            slot,
                            scan,
                            fields,
                        },
                    )
                }
                ChangeFeedProvider::Mongo(table) => {
                    if postgres.contains(&table.domain) {
                        return Err(format!("mixed feed providers for {}", table.domain));
                    }
                    mongo.insert(table.domain.clone());
                    #[cfg(not(feature = "mongodb"))]
                    return Err("MongoDB change feeds require the mongodb feature".into());
                    #[cfg(feature = "mongodb")]
                    {
                        let fields = backfill::document_fields(&table, input)?;
                        (table, Adapter::Mongo(fields))
                    }
                }
            };
            feeds.push(Feed {
                id,
                input: table.input,
                domain: table.domain,
                table: table.table,
                adapter,
            });
        }
        if let Some(name) = inputs.keys().next() {
            return Err(format!("missing change feed {name}"));
        }
        Ok(feeds)
    }
}
