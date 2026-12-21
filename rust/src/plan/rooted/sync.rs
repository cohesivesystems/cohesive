//! Incremental state interpretation for bounded, complete logical images.
//! Only projection work is incremental. The local interpreter scans retained
//! memberships and validates the complete in-memory catalog on every page.
use super::{Check, Coverage, Json, Mapped, Object, RootedPlan, RootedSpec, Window, json, strict};
use crate::plan::codec::runtime::{
    RootedChange, SYNC_LIMIT, SyncPage, SyncReplay, SyncResult, SyncStep,
};
use std::collections::{BTreeMap, BTreeSet};

impl RootedSpec {
    pub(super) fn impact(&self, change: &RootedChange) -> Check<super::RootedImpact> {
        let spec = self;
        let (source, owner, lookup) = if change.input == spec.root.name {
            (&spec.root, &spec.root.key, None)
        } else if let Some(child) = spec.children.iter().find(|c| c.input.name == change.input) {
            (&child.input, &child.owner, None)
        } else {
            let input = spec
                .optional
                .iter()
                .flatten()
                .chain(
                    spec.children
                        .iter()
                        .flat_map(|c| c.optional.iter().flatten()),
                )
                .map(|edge| &edge.input)
                .find(|input| input.name == change.input)
                .ok_or_else(|| format!("{}: unknown change input", change.input))?;
            (input, &input.key, Some(change.input.clone()))
        };
        let mut keys = Vec::with_capacity(2);
        for (index, image) in [&change.before, &change.after].into_iter().enumerate() {
            let Some(image) = image else { continue };
            let row = image.as_object().ok_or("expected a logical row")?;
            source.check_row(row, index, &Default::default())?;
            if row.len() != source.fields.0.len() {
                return Err(format!("{}: unexpected image fields", source.name));
            }
            let text = |field: &str| {
                image[field]
                    .as_str()
                    .filter(|s| !s.is_empty())
                    .ok_or_else(|| format!("{}: invalid identity or owner {field}", source.name))
            };
            text(&source.key)?;
            let key = text(owner)?;
            if keys.first().is_none_or(|first| first != key) {
                keys.push(key.to_owned());
            }
        }
        if keys.is_empty() {
            return Err("expected before or after image".into());
        }
        Ok(super::RootedImpact { keys, lookup })
    }
}

// Contributions are keyed by *source* root. A derived destination can
// survive one root's deletion, or change identity without changing roots.
pub(super) struct Branch<'a> {
    plan: &'a RootedPlan,
    target: &'a str,
    derived_key: Option<&'a str>,
    contributions: BTreeMap<String, (super::Dependencies, Json)>,
}

impl<'a> Branch<'a> {
    pub(super) fn view(plan: &'a RootedPlan) -> Self {
        Self {
            plan,
            target: &plan.spec.target.id,
            derived_key: None,
            contributions: BTreeMap::new(),
        }
    }

    pub(super) fn migration(plan: &'a RootedPlan, target: &'a str, key: &'a str) -> Self {
        Self {
            target,
            derived_key: Some(key),
            ..Self::view(plan)
        }
    }

    fn affected(&self, changes: &[RootedChange]) -> Check<BTreeSet<String>> {
        let mut roots = BTreeSet::new();
        for change in changes {
            let impact = self.plan.spec.impact(change)?;
            if let Some(input) = impact.lookup {
                for key in impact.keys {
                    let dependency = (input.clone(), key);
                    for (root, (links, _)) in &self.contributions {
                        if links.contains(&dependency) {
                            roots.insert(root.clone());
                        }
                    }
                }
            } else {
                roots.extend(impact.keys);
            }
        }
        Ok(roots)
    }

    fn refresh(&mut self, snapshot: &Object, selected: Option<&BTreeSet<String>>) -> Check<()> {
        let mut trace = super::Trace {
            selected,
            ..Default::default()
        };
        let coverage = if self.derived_key.is_some() {
            Coverage::Total
        } else {
            Coverage::Read
        };
        let Mapped::Rows { rows, .. } = self.plan.project(
            snapshot,
            &[],
            Window::all(),
            &[],
            coverage,
            Some(&mut trace),
        )?
        else {
            return Err("unresolved synchronization join".into());
        };
        if selected.is_none() {
            self.contributions.clear();
        }
        if let Some(keys) = selected {
            for key in keys {
                self.contributions.remove(key);
            }
        }
        for ((root, links), row) in trace.roots.into_iter().zip(rows) {
            self.contributions.insert(root, (links, row));
        }
        Ok(())
    }

    fn materialize(&self, bytes: &mut usize) -> Check<BTreeMap<String, Json>> {
        let mut rows = BTreeMap::new();
        for (root, (_, value)) in &self.contributions {
            if let Some(key) = self.derived_key {
                super::migration::contribute(&mut rows, key, value.clone(), bytes)
                    .map_err(|e| format!("{}: {e}", self.target))?;
            } else {
                rows.insert(root.clone(), value.clone());
            }
        }
        Ok(rows)
    }
}

fn publish(branches: &[Branch<'_>]) -> Check<BTreeMap<String, BTreeMap<String, Json>>> {
    let mut bytes = 0;
    let mut extents = BTreeMap::new();
    for branch in branches {
        extents.insert(branch.target.to_owned(), branch.materialize(&mut bytes)?);
    }
    if serde_json::to_vec(&extents)
        .map_err(|e| e.to_string())?
        .len()
        > super::migration::SNAPSHOT_BYTES
    {
        return Err("synchronization projection too large".into());
    }
    Ok(extents)
}

#[cfg(feature = "databases")]
impl crate::plan::runtime::Subscription {
    pub(crate) fn consumer(&self) -> Check<&str> {
        super::check_target(&self.target)?;
        Ok(&self.target.id)
    }
}

/// An admitted graph owns its logical plans independently of offline storage.
/// Each poll borrows them to build a private working set for that attempt.
#[cfg(feature = "databases")]
pub(crate) enum MaintenancePlan {
    View(Box<RootedPlan>, Option<crate::plan::codec::Target>),
    Migration(Vec<super::migration::Extent>, crate::plan::codec::Target),
}

// Site IDs contain a compact Lean JSON tuple. The spelling is part of
// identity, including Lean's long escapes for backspace, tab and form feed.
#[cfg(feature = "databases")]
fn site(owner: &str, role: &str, input: &str) -> String {
    use serde::Serialize;
    use serde_json::ser::{CharEscape, CompactFormatter, Formatter, Serializer};
    use std::io::{Result, Write};

    struct Lean;
    impl Formatter for Lean {
        fn write_char_escape<W: Write + ?Sized>(
            &mut self,
            w: &mut W,
            ch: CharEscape,
        ) -> Result<()> {
            use CharEscape::*;
            CompactFormatter.write_char_escape(
                w,
                match ch {
                    Backspace => AsciiControl(8),
                    Tab => AsciiControl(9),
                    FormFeed => AsciiControl(12),
                    other => other,
                },
            )
        }
    }
    let mut out = Serializer::with_formatter(Vec::new(), Lean);
    [owner, role, input]
        .serialize(&mut out)
        .expect("strings into memory");
    String::from_utf8(out.into_inner()).expect("UTF-8 JSON")
}

#[cfg(feature = "databases")]
impl MaintenancePlan {
    pub(crate) fn prepare(
        graph: crate::plan::runtime::MaintenanceGraph,
        source_schema: Option<crate::plan::codec::Target>,
        revision: String,
    ) -> Check<Self> {
        use crate::plan::runtime::MaintenanceGraph;
        match graph {
            MaintenanceGraph::View(view) => {
                if let Some(schema) = &source_schema {
                    super::check_target(schema)?;
                    if schema.id.trim_matches([' ', '\n', '\r', '\t']).is_empty()
                        || schema.id.contains('\0')
                    {
                        return Err("invalid change catalog identity".into());
                    }
                }
                Ok(Self::View(
                    Box::new(RootedPlan::unplaced(*view, revision)?),
                    source_schema,
                ))
            }
            MaintenanceGraph::Migration(mappings) => {
                if source_schema.is_some() {
                    return Err("migration already declares its source schema".into());
                }
                let (extents, catalog) = super::migration::retained(mappings, &revision)?;
                Ok(Self::Migration(extents, catalog))
            }
        }
    }

    // A declared view can share a log with a different projection only
    // when the complete captured input set and all identity rules agree.
    // The publication still pins its own executable graph and deployment.
    pub(crate) fn capture_schema(&self) -> Option<Json> {
        let Self::View(view, Some(schema)) = self else {
            return None;
        };
        let roles: BTreeMap<_, _> = view
            .spec
            .scoped_inputs()
            .map(|(input, owner)| {
                let nullable: BTreeSet<_> = input.nullable.iter().collect();
                (
                    &input.name,
                    json!([input.fields, nullable, input.key, owner]),
                )
            })
            .collect();
        Some(json!([schema, roles]))
    }

    // Project the same scoped references as Synchronization.site in Lean.
    // This is inspection only. The typed root mappings below already hold
    // all fields, keys and owner scopes needed to evaluate the identity scans.
    pub(crate) fn streams(&self, source: &str) -> Json {
        use crate::plan::{codec::Target, infra::Stream};
        let catalog = match self {
            Self::View(view, schema) => schema.as_ref().unwrap_or(&view.spec.target),
            Self::Migration(_, catalog) => catalog,
        };
        let stream = site(&catalog.id, "stream", source);
        let inputs = self
            .program()
            .inputs()
            .into_keys()
            .map(|name| {
                let target = Target {
                    id: site(&stream, "feed", name),
                    revision: catalog.revision,
                };
                (name.to_owned(), json!(Stream::Changes(target)))
            })
            .collect();
        Json::Object(inputs)
    }

    pub(crate) fn program(&self) -> Program<'_> {
        match self {
            Self::View(view, _) => Program(vec![Branch::view(view)]),
            Self::Migration(extents, _) => super::migration::program(extents),
        }
    }
}

// Shared interpretation for local replay and database-backed subscriptions.
// A cold worker reconstructs memberships from the last committed snapshot,
// independent of the length of the retained history.
pub(crate) struct Program<'a>(pub(super) Vec<Branch<'a>>);

impl Program<'_> {
    pub(crate) fn revision(&self) -> &str {
        // Admission requires at least one destination and pins the whole artifact.
        &self.0[0].plan.revision
    }

    pub(super) fn inputs(&self) -> BTreeMap<&str, &super::MappingSource> {
        self.0
            .iter()
            .flat_map(|branch| {
                branch
                    .plan
                    .spec
                    .inputs()
                    .map(|source| (source.name.as_str(), source))
            })
            .collect()
    }

    pub(crate) fn start(&mut self, snapshot: &Object) -> Check<SyncResult> {
        let inputs = self.inputs();
        if inputs.len() != snapshot.len() {
            return Err("incomplete baseline".into());
        }
        for (name, input) in inputs {
            let rows = snapshot
                .get(name)
                .and_then(Json::as_array)
                .ok_or_else(|| format!("missing synchronization input {name}"))?;
            super::migration::check_rows(input, rows)?;
        }
        for branch in &mut self.0 {
            branch.refresh(snapshot, None)?;
        }
        Ok(SyncResult {
            revision: self.revision().to_owned(),
            extents: publish(&self.0)?,
            checkpoints: BTreeMap::new(),
            trace: vec![],
        })
    }

    pub(crate) fn input<'p>(&self, page: &'p SyncPage) -> Check<&'p str> {
        let input = &page
            .changes
            .first()
            .ok_or("empty synchronization page")?
            .input;
        if page.changes.len() > SYNC_LIMIT || page.changes.iter().any(|c| &c.input != input) {
            return Err("expected one bounded feed per page".into());
        }
        let branch = self
            .0
            .iter()
            .find(|b| b.plan.spec.inputs().any(|i| &i.name == input))
            .ok_or_else(|| format!("unknown input {input}"))?;
        for change in &page.changes {
            branch.plan.spec.impact(change)?;
        }
        Ok(input)
    }

    // Mutation is confined to the candidate. On error the caller must discard
    // it and start again from a trusted baseline or the committed snapshot.
    pub(crate) fn advance(
        &mut self,
        snapshot: &mut Object,
        result: &mut SyncResult,
        page: &SyncPage,
    ) -> Check<()> {
        let input = self.input(page)?;
        let previous = result.checkpoints.get(input).copied().unwrap_or(0);
        if previous.checked_add(1) != Some(page.position) {
            return Err(format!("{input}: stale, conflicting or skipped position"));
        }
        let rows = snapshot
            .get_mut(input)
            .and_then(Json::as_array_mut)
            .ok_or("missing feed")?;
        for change in &page.changes {
            if let Some(before) = &change.before {
                let index = rows
                    .iter()
                    .position(|r| r == before)
                    .ok_or_else(|| format!("{input}: stale before image"))?;
                rows.swap_remove(index);
            }
            if let Some(after) = &change.after {
                rows.push(after.clone());
            }
        }
        let source = self
            .0
            .iter()
            .flat_map(|b| b.plan.spec.inputs())
            .find(|i| i.name == input)
            .ok_or("missing synchronization input")?;
        super::migration::check_rows(source, rows)?;
        let mut affected = BTreeMap::new();
        for branch in &mut self.0 {
            if branch.plan.spec.inputs().any(|i| i.name == input) {
                let roots = branch.affected(&page.changes)?;
                branch.refresh(snapshot, Some(&roots))?;
                affected.insert(branch.target.to_owned(), roots.into_iter().collect());
            }
        }
        result.extents = publish(&self.0)?;
        result.checkpoints.insert(input.to_owned(), page.position);
        result.trace.push(SyncStep {
            input: input.to_owned(),
            position: page.position,
            affected,
        });
        Ok(())
    }

    pub(super) fn replay(mut self, bytes: &[u8]) -> Check<Json> {
        let SyncReplay {
            baseline: mut snapshot,
            pages,
        } = strict::request_object(bytes).map_err(|e| format!("synchronization: {e}"))?;
        if pages.len() > SYNC_LIMIT {
            return Err("replay page limit exceeded".into());
        }
        let mut result = self.start(&snapshot)?;
        let mut latest = BTreeMap::new();
        for page in &pages {
            let input = &page
                .changes
                .first()
                .ok_or("empty synchronization page")?
                .input;
            if latest.get(input) != Some(&page) {
                self.advance(&mut snapshot, &mut result, page)?;
                latest.insert(input, page);
            }
        }
        Ok(json!(result))
    }
}
