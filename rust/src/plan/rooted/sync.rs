//! Incremental state interpretation for bounded, complete logical images.
//! Only projection work is incremental. The local interpreter scans retained
//! memberships and validates the complete in-memory catalog on every page.
use super::{Check, Coverage, Json, Mapped, Object, RootedPlan, RootedSpec, Window, json, strict};
use crate::plan::codec::runtime::{RootedChange, SYNC_LIMIT, SyncReplay, SyncResult, SyncStep};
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

// Exact before images ensure the input log extends this baseline. Every
// operation is private to this call. Failure exposes neither a partial
// destination nor an advanced cursor. Recovery replays the retained prefix.
pub(super) fn replay(mut branches: Vec<Branch<'_>>, bytes: &[u8]) -> Check<Json> {
    let revision = branches
        .first()
        .ok_or("empty synchronization")?
        .plan
        .revision
        .clone();
    let SyncReplay {
        baseline: mut snapshot,
        pages,
    } = strict::request_object(bytes).map_err(|e| format!("synchronization: {e}"))?;
    let inputs: BTreeMap<_, _> = branches
        .iter()
        .flat_map(|branch| {
            branch
                .plan
                .spec
                .inputs()
                .map(|source| (source.name.as_str(), source))
        })
        .collect();
    if inputs.len() != snapshot.len() || pages.len() > SYNC_LIMIT {
        return Err("incomplete baseline or replay page limit exceeded".into());
    }
    for (name, input) in &inputs {
        let rows = snapshot
            .get(*name)
            .and_then(Json::as_array)
            .ok_or_else(|| format!("missing synchronization input {name}"))?;
        super::migration::check_rows(input, rows)?;
    }
    for branch in &mut branches {
        branch.refresh(&snapshot, None)?;
    }
    let mut extents = publish(&branches)?;
    let mut positions = BTreeMap::new();
    let mut trace = Vec::new();
    for page in &pages {
        let input = &page
            .changes
            .first()
            .ok_or("empty synchronization page")?
            .input;
        let source = inputs
            .get(input.as_str())
            .ok_or_else(|| format!("unknown input {input}"))?;
        if page.changes.len() > SYNC_LIMIT || page.changes.iter().any(|c| &c.input != input) {
            return Err("expected one bounded feed per page".into());
        }
        if positions.get(input) == Some(&page) {
            continue;
        }
        let previous = positions.get(input).map_or(0, |last| last.position);
        if page.position != previous + 1 {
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
        super::migration::check_rows(source, rows)?;
        let mut dirty = BTreeMap::new();
        for branch in &mut branches {
            if branch.plan.spec.inputs().any(|i| &i.name == input) {
                let roots = branch.affected(&page.changes)?;
                branch.refresh(&snapshot, Some(&roots))?;
                dirty.insert(branch.target.to_owned(), roots.into_iter().collect());
            }
        }
        extents = publish(&branches)?;
        positions.insert(input, page);
        trace.push(SyncStep {
            input: input.clone(),
            position: page.position,
            affected: dirty,
        });
    }
    let checkpoints: BTreeMap<_, _> = positions
        .iter()
        .map(|(name, page)| ((*name).clone(), page.position))
        .collect();
    Ok(json!(SyncResult {
        revision,
        extents,
        checkpoints,
        trace
    }))
}
