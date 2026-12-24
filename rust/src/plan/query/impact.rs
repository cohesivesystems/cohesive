//! Selective page invalidation is an inverse query over necessary equalities.
//! Follow slot provenance through lexical arguments, never field spellings.
//! The caller retains a bounded full refresh for every unproven source.
use super::{Expr, Node, Prepared, QueryPlan, access::leading_equalities, wire::Path};
use crate::plan::infra::ReadTable;
use crate::plan::publication::PagePublication;
use serde::Serialize;
use std::collections::BTreeMap;

/// A physical plan derived at admission, never deserialized from the model.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(tag = "strategy", rename_all = "camelCase")]
pub(crate) enum Impact {
    All,
    Direct {
        column: String,
    },
    Through {
        column: String,
        parent: String,
        key: String,
        page: String,
    },
}

impl Impact {
    fn column(&self) -> Option<&String> {
        match self {
            Self::Direct { column } | Self::Through { column, .. } => Some(column),
            Self::All => None,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Origin {
    Page,
    Parent,
    Unknown,
}

fn origin(expr: &Expr<Path>, row: &[Origin], args: &[Origin]) -> Origin {
    match expr {
        Expr::Command(p) if p.len() == 1 => args[p[0]],
        Expr::Entity(p) if p.len() == 1 => row[p[0]],
        _ => Origin::Unknown,
    }
}

struct Analysis<'a> {
    query: &'a QueryPlan,
    page: &'a PagePublication,
    parent: &'a ReadTable,
    // Each occurrence must prove the same restriction. All is absorbing.
    scans: Vec<Option<Impact>>,
}

impl Analysis<'_> {
    fn scan(&mut self, slot: usize, test: Option<&Expr<Path>>, args: &[Origin]) -> Vec<Origin> {
        let entity = &self.query.sources[slot].entity;
        let mut row = vec![Origin::Unknown; entity.fields.0.len()];
        let previous = self.scans[slot].replace(Impact::All);
        let Some((field, param)) = test.and_then(|p| leading_equalities(p).next()) else {
            return row;
        };
        let column = &entity.fields.0[field].0;
        row[field] = args[param];
        if entity.id == self.page.subject.id {
            // The enrollment trigger runs before invalidation. Both images
            // of an owner edit cover newly populated and retired locations.
            if column == &self.page.column
                && args[param] == Origin::Page
                && previous
                    .as_ref()
                    .is_none_or(|r| matches!(r, Impact::Direct { column: c } if c == column))
            {
                self.scans[slot] = Some(Impact::Direct {
                    column: column.clone(),
                });
            }
            if column == &self.page.column
                && args[param] == Origin::Page
                && let [key] = self.parent.keys.as_slice()
                && let Ok((index, _)) = entity.fields.resolve(key)
                && index != field
            {
                row[index] = Origin::Parent;
            }
        } else if previous.is_none() && column != &entity.partition {
            self.scans[slot] = Some(match args[param] {
                Origin::Page => Impact::Direct {
                    column: column.clone(),
                },
                Origin::Parent => Impact::Through {
                    column: column.clone(),
                    parent: self.parent.table.clone(),
                    key: self.parent.keys[0].clone(),
                    page: self.page.column.clone(),
                },
                Origin::Unknown => Impact::All,
            });
        }
        row
    }

    fn visit(&mut self, node: &Prepared, args: &[Origin]) -> Vec<Origin> {
        match node {
            Node::Scan(i) => self.scan(*i, None, args),
            Node::Filter(input, predicate) => match &**input {
                Node::Scan(i) => self.scan(*i, Some(predicate), args),
                other => self.visit(other, args),
            },
            Node::SumOver(_, input, ..) => {
                let mut r = self.visit(input, args);
                r.insert(0, Origin::Unknown);
                r
            }
            Node::Join(left, right, _, cols, _) => {
                self.visit(left, args);
                self.visit(right, args);
                vec![Origin::Unknown; cols.len()]
            }
            Node::Page(input, _) => self.visit(input, args),
            Node::Project(input, columns) => {
                let row = self.visit(input, args);
                columns.iter().map(|(_, e)| origin(e, &row, args)).collect()
            }
            Node::Bind(_, outer, child, _, bindings, _) => {
                let mut row = self.visit(outer, args);
                let params: Vec<_> = bindings
                    .iter()
                    .map(|(_, e)| origin(e, &row, args))
                    .collect();
                self.visit(child, &params);
                row.insert(0, Origin::Unknown);
                row
            }
            Node::Group(input, _, measures) => {
                self.visit(input, args);
                vec![Origin::Unknown; measures.len()]
            }
            Node::LeftJoin(_, left, right, _, required, _) => {
                self.visit(left, args);
                self.visit(right, args);
                vec![Origin::Unknown; required.len() + 1]
            }
        }
    }
}

impl QueryPlan {
    pub(super) fn page_scans(
        &self,
        p: &PagePublication,
        parent: &ReadTable,
    ) -> Vec<Option<Impact>> {
        let mut analysis = Analysis {
            query: self,
            page: p,
            parent,
            scans: vec![None; self.sources.len()],
        };
        if self.params.0.len() == 1 {
            analysis.visit(&self.plan, &[Origin::Page]);
        }
        analysis.scans
    }

    /// Identity is the logical selector. Adapters resolve it to their own
    /// physical document key. Unproven source uses keep broad invalidation.
    pub(crate) fn entity_impact(
        &self,
        page: &PagePublication,
        tables: &[ReadTable],
    ) -> BTreeMap<String, Impact> {
        let Some(parent) = tables.iter().find(|t| t.subject == page.subject) else {
            return BTreeMap::new();
        };
        self.source_slots()
            .zip(self.page_scans(page, parent))
            .filter(|(e, _)| !tables.iter().any(|t| t.subject.id == e.id))
            .map(|(e, route)| {
                let impact = match route {
                    Some(r @ (Impact::Direct { .. } | Impact::Through { .. }))
                        if r.column() == Some(&e.identity) =>
                    {
                        r
                    }
                    _ => Impact::All,
                };
                (e.id.clone(), impact)
            })
            .collect()
    }

    /// Bind the sole HTTP key to parameter zero. A table mapped to several
    /// logical sources has no unique trigger route and stays conservative.
    pub(crate) fn page_impact(
        &self,
        p: &PagePublication,
        tables: &[ReadTable],
    ) -> BTreeMap<String, Impact> {
        let mut results = BTreeMap::new();
        let Some(parent) = tables.iter().find(|t| t.subject == p.subject) else {
            return results;
        };
        let mut scans = self.page_scans(p, parent);
        for table in tables {
            let impact = self
                .sources
                .iter()
                .position(|s| s.entity.id == table.subject.id)
                .and_then(|slot| {
                    let entity = &self.sources[slot].entity;
                    let route = scans[slot].take()?;
                    // Synthetic row identity isn't a physical trigger column.
                    match &route {
                        Impact::Direct { column } | Impact::Through { column, .. }
                            if column == &entity.identity =>
                        {
                            None
                        }
                        _ => Some(route),
                    }
                })
                .unwrap_or(Impact::All);
            results
                .entry(table.table.clone())
                .and_modify(|r| *r = Impact::All)
                .or_insert(impact);
        }
        results
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::plan::query::{Kind, Shape, wire::Mode};
    use serde_json::json;

    // Exercise the same field under two different argument bindings.
    // Both slots have text type. Only one is the parent's primary key.
    fn fixture(
        argument: Expr<Path>,
        repeated: bool,
    ) -> (QueryPlan, PagePublication, Vec<ReadTable>) {
        let fixture: serde_json::Value =
            serde_json::from_str(include_str!("../query_vectors.json")).unwrap();
        let mut model = fixture["queries"]["stats"]["model"].clone();
        let mut owner = model["entities"][0].clone();
        owner["id"] = json!("owner");
        model["entities"].as_array_mut().unwrap().push(owner);
        let mut query =
            QueryPlan::prepare(serde_json::from_value(model).unwrap(), "test".into()).unwrap();
        let lookup = |slot, field| {
            Box::new(Node::Filter(
                Box::new(Node::Scan(slot)),
                Expr::Eq(
                    Box::new(Expr::Command(vec![0])),
                    Box::new(Expr::Entity(vec![field])),
                ),
            ))
        };
        let args = Shape(vec![("site".into(), Kind::Text)]);
        query.params = args.clone();
        let mut input = lookup(query.sources.len() - 1, 3);
        if repeated {
            input = Box::new(Node::Bind(
                "other".into(),
                input,
                Box::new(Node::Scan(0)),
                Shape(vec![]),
                vec![],
                Mode::Exists,
            ));
        }
        query.plan = Node::Bind(
            "children".into(),
            input,
            lookup(0, 2),
            args,
            vec![("site".into(), argument)],
            Mode::Collect,
        );
        let page = serde_json::from_value(json!({
            "subject":{"id":"owner","revision":4},"column":"sku","endpoint":"pages",
            "items":"items","maxKeys":4,"control":"/go","alias":"test","connection":"search"
        }))
        .unwrap();
        let tables: Vec<ReadTable> = serde_json::from_value(json!([
            {"subject":{"id":"owner","revision":4},"keys":["orderId"],"table":"owners"},
            {"subject":{"id":"example/reservation","revision":4},"keys":["sku"],"table":"items"}
        ]))
        .unwrap();
        (query, page, tables)
    }

    fn plan(argument: Expr<Path>, repeated: bool) -> Impact {
        let (query, page, tables) = fixture(argument, repeated);
        query.page_impact(&page, &tables)["items"].clone()
    }

    #[test]
    fn shared_physical_table_cannot_use_one_subjects_observed_fields() {
        let (query, page, mut tables) = fixture(Expr::Entity(vec![2]), false);
        assert!(matches!(
            query.page_impact(&page, &tables)["items"],
            Impact::Through { .. }
        ));
        tables[0].table = tables[1].table.clone();
        assert_eq!(query.page_impact(&page, &tables)["items"], Impact::All);
    }

    #[test]
    fn all_owner_occurrences_must_prove_the_same_page() {
        let (mut q, page, tables) = fixture(Expr::Entity(vec![2]), false);
        let owner = q.sources.len() - 1;
        let lookup = |field| {
            Box::new(Node::Filter(
                Box::new(Node::Scan(owner)),
                Expr::Eq(
                    Box::new(Expr::Command(vec![0])),
                    Box::new(Expr::Entity(vec![field])),
                ),
            ))
        };
        for (first, second, direct) in [(3, 3, true), (2, 3, false), (3, 2, false)] {
            q.plan = Node::Bind(
                "again".into(),
                lookup(first),
                lookup(second),
                q.params.clone(),
                vec![("site".into(), Expr::Command(vec![0]))],
                Mode::Exists,
            );
            assert_eq!(
                matches!(
                    q.page_impact(&page, &tables)["owners"],
                    Impact::Direct { .. }
                ),
                direct
            );
        }
    }

    #[test]
    fn bounded_snapshot_requires_a_proof_for_every_source() {
        let (mut q, page, tables) = fixture(Expr::Entity(vec![2]), false);
        let compile = |q: &QueryPlan| {
            super::super::tables::page_statement(q, &tables, &page, &[], "local").unwrap()
        };
        // Two unused inputs have no proof. Do not drop them from the snapshot.
        assert!(compile(&q).is_none());
        q.sources
            .retain(|s| tables.iter().any(|t| t.subject.id == s.entity.id));
        let Node::Bind(_, outer, _, _, _, _) = &mut q.plan else {
            panic!()
        };
        let Node::Filter(owner, _) = outer.as_mut() else {
            panic!()
        };
        **owner = Node::Scan(1);
        let sql = compile(&q).unwrap();
        assert!(sql.contains("JOIN") && sql.contains("ORDER BY") && sql.contains("LIMIT"));
        let Node::Bind(_, _, _, _, bindings, _) = &mut q.plan else {
            panic!()
        };
        bindings[0].1 = Expr::Entity(vec![0]);
        assert!(compile(&q).is_none());
    }

    #[test]
    fn ledger_requires_identity_and_separates_external_tables() {
        let (mut q, page, tables) = fixture(Expr::Entity(vec![2]), false);
        let owner_only = &tables[..1];
        let id = &tables[1].subject.id;
        assert_eq!(q.entity_impact(&page, owner_only)[id], Impact::All);
        let identity = &q.sources[0].entity.identity;
        let (index, _) = q.sources[0].entity.fields.resolve(identity).unwrap();
        let Node::Bind(_, _, child, _, _, _) = &mut q.plan else {
            panic!()
        };
        let Node::Filter(_, test) = child.as_mut() else {
            panic!()
        };
        *test = Expr::Eq(
            Box::new(Expr::Command(vec![0])),
            Box::new(Expr::Entity(vec![index])),
        );
        assert!(matches!(
            q.entity_impact(&page, owner_only)[id],
            Impact::Through { .. }
        ));
        assert!(!q.entity_impact(&page, &tables).contains_key(id));
        assert_eq!(q.page_impact(&page, &tables)["items"], Impact::All);
    }

    #[test]
    fn follow_correlations_only_when_all_contributions_are_constrained() {
        assert_eq!(
            plan(Expr::Entity(vec![2]), false),
            Impact::Through {
                column: "orderId".into(),
                parent: "owners".into(),
                key: "orderId".into(),
                page: "sku".into()
            }
        );
        assert_eq!(
            plan(Expr::Command(vec![0]), false),
            Impact::Direct {
                column: "orderId".into()
            }
        );
        assert_eq!(plan(Expr::Entity(vec![0]), false), Impact::All);
        // The previous bind prepends one field. A second unconstrained
        // occurrence invalidates the otherwise proven parent path.
        assert_eq!(plan(Expr::Entity(vec![3]), true), Impact::All);
    }
}
