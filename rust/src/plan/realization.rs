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

fn qualify(target: &Target, needs: &str, owners: &[Binding]) -> Check<()> {
    let required: Vec<Feature> =
        serde_json::from_str(needs).map_err(|_| "invalid generated requirements")?;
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
        return Err(reject(Rejection::Unsupported));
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
        qualify(&target, REPEATABLE, std::slice::from_ref(&spec.binding))?;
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
impl super::application::Application {
    // Only queries with a scan on this root need the second connection.
    // A catalog may include unused roots. Preserve the logical input slots.
    pub(crate) fn remote_reads(
        &self,
        placement: &super::infra::Cosmos,
    ) -> Check<(String, Vec<usize>)> {
        use super::{application::Action, codec::placement::Demand};
        let id = &placement.binding.subject.id;
        let root = (0..self.roots.len())
            .find(|&r| self.root(r).entity == *id)
            .ok_or("unknown remote root")?;
        let entity = self
            .root(root)
            .domain
            .as_ref()
            .and_then(|d| d.domain.entities.iter().find(|e| e.id == *id))
            .ok_or("missing entity definition")?;
        qualify(
            &Target {
                id: id.clone(),
                revision: entity.revision,
            },
            super::infra::REMOTE,
            std::slice::from_ref(&placement.binding),
        )?;
        if self
            .ops
            .iter()
            .any(|op| op.root == root && matches!(op.action, Action::Create(_)))
            || !valid_id(&placement.database)
            || !valid_id(&placement.container)
            || !(1..=1000).contains(&placement.rows)
            || !(1..=8388608).contains(&placement.bytes)
        {
            return Err("invalid secondary placement or unsupported initializer".into());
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
        Ok((id.clone(), reads))
    }
}
