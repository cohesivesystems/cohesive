//! Admission common to external requests and secondary entity authorities.
//! An offer is conditional. Physical checks still happen on the connection.
use super::{
    Check,
    application::check_target,
    codec::{Target, process::RequestSchema, realization::*},
    frame::semantic_hash,
    interaction::{InteractionPlan, InteractionRuntime, Receiver, RequestPin, RequestTicket},
    strict::Exact,
    valid_id,
};
use serde_json::{json, value::RawValue};

fn qualify(target: &Target, required: &[Feature], owners: &[Binding]) -> Check<()> {
    let mut candidates = owners.iter().filter(|b| b.subject.id == target.id);
    let reject = |why: Rejection| format!("{}@{}: {}", target.id, target.revision, json!(why));
    let owner = candidates
        .next()
        .ok_or_else(|| reject(Rejection::Missing))?;
    if candidates.next().is_some() {
        return Err(reject(Rejection::Ambiguous));
    }
    let offer = &owner.offer;
    if owner.subject != *target
        || check_target(&offer.provider).is_err()
        || offer.provider.id.trim_ascii().is_empty()
        || offer.connection.trim_ascii().is_empty()
    {
        return Err(reject(Rejection::Incompatible));
    }
    if !required.iter().all(|f| offer.provides.contains(f)) {
        let missing: Vec<_> = required
            .iter()
            .filter(|f| !offer.provides.contains(f))
            .collect();
        return Err(format!(
            "{} on {} missing {}",
            reject(Rejection::Unsupported),
            offer.connection,
            json!(missing)
        ));
    }
    Ok(())
}

/// One repeatable JSON calculation bound to a local HTTP connection.
/// The host selects a loopback port. The artifact cannot supply a network origin.
pub struct HttpInteraction {
    name: String,
    port: u16,
    timeout_ms: u64,
    bytes: u64,
    path: String,
    dataset: String,
    provider: Target,
    runtime: InteractionRuntime,
}

impl HttpInteraction {
    /// Admit a Lean export and connect one independently advertised contract.
    /// # Errors
    /// Reject malformed programs, stale schemas, missing capabilities and invalid limits.
    pub fn load(bytes: &[u8], connection: &str, port: u16, capacity: usize) -> Check<Self> {
        if bytes.len() > super::codec::FRAME_LIMIT {
            return Err("HTTP program too large".into());
        }
        let Exact(_) = serde_json::from_slice(bytes).map_err(|e| e.to_string())?;
        let spec: HttpSpec<RequestSchema, &RawValue> =
            serde_json::from_slice(bytes).map_err(|e| format!("HTTP binding: {e}"))?;
        let plan = InteractionPlan::load(super::package_raw(spec.program)?.as_bytes())?;
        let demand = plan.requirement();
        let target = Target {
            id: demand.id.clone(),
            revision: demand.revision,
        };
        let needs: Vec<Feature> =
            serde_json::from_str(REPEATABLE).map_err(|_| "invalid generated requirements")?;
        qualify(&target, &needs, std::slice::from_ref(&spec.binding))?;
        if spec.profile != HTTP
            || port == 0
            || spec.binding.offer.connection != connection
            || !valid_id(&spec.dataset)
            || !spec
                .path
                .strip_prefix('/')
                .is_some_and(|s| s.split('/').all(valid_id))
            || !(1..=30000).contains(&spec.timeout_ms)
            || !(1..=1048576).contains(&spec.bytes)
        {
            return Err("invalid HTTP connection, dataset, path or budget".into());
        }
        let receiver = Receiver {
            name: connection.to_owned(),
            contract: request_pin(&spec.contract)?,
        };
        Ok(Self {
            name: connection.to_owned(),
            port,
            timeout_ms: spec.timeout_ms,
            bytes: spec.bytes,
            path: spec.path,
            dataset: spec.dataset,
            provider: spec.binding.offer.provider,
            runtime: plan.bind(&[receiver], capacity)?,
        })
    }

    /// Execute the original Lean start transition without contacting the service.
    /// # Errors
    /// Returns validation, evaluation and pending capacity failures.
    pub fn start(&mut self, input: serde_json::Value) -> Check<super::interaction::Turn> {
        self.runtime.start(input)
    }

    /// Inspect the current entity, including any outstanding calculation.
    pub fn snapshot(&self) -> serde_json::Value {
        self.runtime.snapshot()
    }

    /// Dispatch a pending ticket without holding an entity lock. Only an exact
    /// 200 or 422 envelope can reach an authored continuation.
    /// # Errors
    /// A timeout, unknown disposition or malformed response leaves the ticket open.
    pub async fn dispatch(
        &mut self,
        ticket: &RequestTicket,
    ) -> Check<super::interaction::Resolution> {
        if ticket.receiver() != self.name {
            return Err("wrong connection".into());
        }
        self.runtime.pending(ticket)?;
        let body =
            json!({"provider":self.provider,"dataset":self.dataset,"input":ticket.payload()});
        let (status, reply) =
            crate::host::connection::post(self.port, &self.path, body, self.timeout_ms, self.bytes)
                .await?;
        if reply["provider"] != json!(self.provider)
            || reply["dataset"] != self.dataset
            || reply.as_object().is_none_or(|o| o.len() != 3)
        {
            return Err("unconfirmed provider, dataset or envelope".into());
        }
        let reply = match status {
            200 => Ok(reply["result"].clone()),
            422 => Err(reply["error"].clone()),
            _ => return Err("unknown provider outcome".into()),
        };
        self.runtime.settle(ticket, reply)
    }
}

pub(super) fn request_pin(contract: &RequestSchema) -> Check<RequestPin> {
    check_target(&contract.target)?;
    Ok(RequestPin {
        id: contract.target.id.clone(),
        revision: contract.target.revision,
        fingerprint: semantic_hash(b"cohesive/request/1/c14n/1\0", json!(contract))?,
    })
}

#[cfg(feature = "databases")]
use super::{
    Capability,
    application::{Action, Application},
    infra,
};

#[cfg(feature = "databases")]
impl super::entities::Entity {
    // Both admission and advisory compilation must accept the same paths.
    pub(super) fn supports_secondary_index(&self, field: &str) -> bool {
        !field.trim_ascii().is_empty()
            && !field.contains('\0')
            && field != self.identity
            && field != self.partition
            && matches!(self.fields.resolve(field), Ok((_, super::Kind::Text)))
    }
}

#[cfg(feature = "databases")]
impl infra::Placement {
    pub(crate) fn root_id(&self) -> &str {
        &self.subject.id
    }
}

/// Admission resolves all operator indexes before connecting physical authorities.
#[cfg(feature = "databases")]
pub(crate) struct RemotePlan {
    pub spec: infra::Cosmos,
    pub components: Vec<infra::Component>,
    pub root: String,
    pub reads: Vec<usize>,
    pub rule: infra::ItemRule,
}

#[cfg(feature = "databases")]
impl Application {
    // Reconstruct the complete ordered witness list from the admitted model.
    // A placement can refine the default, never add a root or alter its demand.
    pub(crate) fn storage_plan(
        &self,
        i: &infra::Infrastructure<
            infra::Placement,
            infra::ImportPlan,
            infra::BackfillPlan,
            infra::MaterializedTable,
        >,
        pg: &infra::Postgres,
        rules: &[infra::Rule],
    ) -> Check<(Vec<infra::Witness>, Vec<RemotePlan>)> {
        use infra::{Resource, Strategy};
        use std::collections::BTreeMap;
        let mut resources = BTreeMap::new();
        for resource in &i.resources {
            let name = match resource {
                Resource::Postgres(p) | Resource::Projection(p) => &p.connection,
                Resource::Cosmos(c) => &c.offer.connection,
            };
            if !valid_id(name) || resources.insert(name, resource).is_some() {
                return Err(format!("{name}: invalid or duplicate resource"));
            }
        }
        let mut placements = BTreeMap::new();
        for p in &i.placements {
            if !resources.contains_key(&p.resource) {
                return Err(format!("{}: missing resource", p.resource));
            }
            use infra::Component;
            if p.components.is_empty()
                || p.components.len() > infra::PARTITION_LIMIT
                || p.components
                    .iter()
                    .any(|c| matches!(c, Component::Fixed(v) if !valid_id(v)))
                || matches!(p.components.as_slice(), [Component::Fixed(_)])
            {
                return Err(format!("{}: invalid partition components", p.subject.id));
            }
            if placements.insert(&p.subject.id, p).is_some() {
                return Err(format!("{}: ambiguous placement", p.subject.id));
            }
        }
        let item_rules: Vec<infra::ItemRule> =
            serde_json::from_str(infra::ITEM_RULES).map_err(|_| "invalid generated item rules")?;
        let receipt = self.receipt_requirement()?;
        let mut remotes = Vec::new();
        let mut witnesses = Vec::new();
        for root in 0..self.roots.len() {
            let plan = self.root(root);
            let id = &plan.entity;
            let entity = plan.root_entity()?;
            let subject = Target {
                id: id.clone(),
                revision: entity.revision,
            };
            let placement = placements.remove(id);
            if placement.is_some_and(|p| p.subject != subject) {
                return Err(format!("{id}: incompatible placement"));
            }
            let name = placement.map_or(&pg.connection, |p| &p.resource);
            if let Some(fields) = placement.and_then(|p| p.indexes.as_ref()) {
                if name != &pg.connection
                    || fields.is_empty()
                    || id.contains('\0')
                    || fields.windows(2).any(|w| w[0] >= w[1])
                {
                    return Err(format!(
                        "{id} on {name}: unsupported or noncanonical secondary indexes"
                    ));
                }
                for field in fields {
                    if !entity.supports_secondary_index(field) {
                        return Err(format!("{id}: invalid secondary index field {field:?}"));
                    }
                }
            }
            let creates = self
                .ops
                .iter()
                .any(|op| op.root == root && matches!(op.action, Action::Create(_)));
            let serialized = self.serialized_root(root);
            let strategy = match resources.get(name).ok_or("missing or reused resource")? {
                Resource::Projection(_) => {
                    return Err("projection database cannot own entities".into());
                }
                Resource::Postgres(_) => {
                    if placement.is_some_and(|p| !p.independent.is_empty()) {
                        return Err("unexpected independent reads".into());
                    }
                    Strategy::Transaction
                }
                Resource::Cosmos(c) => {
                    let p = placement.ok_or("missing placement")?;
                    if serialized {
                        return Err(format!(
                            "{id} on {name}: serialized commands require the transaction to own the state and receipt"
                        ));
                    }
                    if creates {
                        return Err(format!("{id}: unsupported item requirement"));
                    }
                    remotes.push(self.remote_plan(c, p, receipt, &item_rules)?);
                    resources.remove(name);
                    Strategy::ConditionalItem
                }
            };
            for requirement in std::iter::once(receipt)
                .chain(creates.then_some(Capability::CreateIfAbsent))
                .chain(serialized.then_some(Capability::SerializedCommands))
            {
                if strategy == Strategy::Transaction
                    && !rules.iter().any(|r| r.requirement == requirement)
                {
                    return Err(format!("{id}: missing transaction rule"));
                }
                witnesses.push(infra::Witness {
                    obligation: infra::Obligation {
                        subject: subject.clone(),
                        requirement,
                    },
                    resource: name.clone(),
                    strategy: strategy.clone(),
                });
            }
        }
        resources.retain(|_, r| !matches!(r, Resource::Projection(_)));
        if !placements.is_empty() || resources.len() != 1 {
            return Err("unknown placement or unused resource".into());
        }
        Ok((witnesses, remotes))
    }

    fn remote_plan(
        &self,
        spec: &infra::Cosmos,
        placement: &infra::Placement,
        need: Capability,
        rules: &[infra::ItemRule],
    ) -> Check<RemotePlan> {
        use super::codec::placement::Demand;
        let id = &placement.subject.id;
        let mut matches = rules.iter().filter(|r| r.requirement == need);
        let rule = matches.next().ok_or("missing item rule")?;
        if matches.next().is_some() || rule.features.is_empty() {
            return Err("ambiguous or empty item rule".into());
        }
        qualify(
            &placement.subject,
            &rule.features,
            &[Binding {
                subject: placement.subject.clone(),
                offer: spec.offer.clone(),
            }],
        )?;
        if !valid_id(&spec.database)
            || !valid_id(&spec.container)
            || !(1..=1000).contains(&spec.rows)
            || !(1..=8388608).contains(&spec.bytes)
        {
            return Err("invalid secondary placement".into());
        }
        let mut reads = Vec::new();
        for (index, q) in self.queries() {
            if q.demands()
                .iter()
                .any(|r| matches!(&r.demand, Demand::Scan{id: name,..} if name.as_str() == id))
            {
                if !placement.independent.contains(&q.target) {
                    return Err(format!("{} requires explicit independent reads", q.id()));
                }
                reads.push(index);
            }
        }
        if reads.len() != placement.independent.len() {
            return Err("stale or duplicate independent query".into());
        }
        Ok(RemotePlan {
            root: id.clone(),
            reads,
            spec: spec.clone(),
            components: placement.components.clone(),
            rule: rule.clone(),
        })
    }
}
