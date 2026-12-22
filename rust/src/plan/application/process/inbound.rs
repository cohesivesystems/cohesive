//! Only the winner creates a linear obligation. Admission and replay share
//! the same binding checks. Correlation metadata stays out of expressions.
use super::*;
use crate::plan::codec::process::{MAX_AWAIT_CLAUSES, Response};
use serde::Serialize;

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Family {
    pub(super) ticket: String,
    pub(super) request: Target,
    pub(super) outcomes: Responses,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Answer {
    pub(super) contract: Target,
    pub(super) shape: Shape,
}

pub(super) type Responses = BTreeMap<String, Answer>;

impl Family {
    pub(super) fn prepare(
        ticket: String,
        request: Target,
        responses: Vec<Response>,
    ) -> Check<Self> {
        if !valid_id(&ticket) || ticket == "input" {
            return Err("invalid request ticket".into());
        }
        Ok(Self {
            ticket,
            request,
            outcomes: Self::responses(responses)?,
        })
    }

    pub(super) fn responses(responses: Vec<Response>) -> Check<Responses> {
        if !(1..=MAX_AWAIT_CLAUSES).contains(&responses.len()) {
            return Err("invalid request response count".into());
        }
        let mut contracts = BTreeSet::new();
        let mut outcomes = BTreeMap::new();
        for Response {
            contract,
            outcome,
            payload,
        } in responses
        {
            super::super::check_target(&contract)?;
            payload.validate_reply(1)?;
            if outcome.trim().is_empty()
                || !contracts.insert(contract.clone())
                || outcomes
                    .insert(
                        outcome,
                        Answer {
                            contract,
                            shape: payload,
                        },
                    )
                    .is_some()
            {
                return Err("duplicate or invalid response contract or outcome".into());
            }
        }
        Ok(outcomes)
    }
}

#[derive(Clone)]
pub(super) struct Obligation {
    pub(super) family: Family,
    #[cfg(all(feature = "databases", unix))]
    correlation: Option<(String, String)>,
}
impl Obligation {
    pub(super) fn declared(family: &Family) -> Self {
        Self {
            family: family.clone(),
            #[cfg(all(feature = "databases", unix))]
            correlation: None,
        }
    }
    #[cfg(all(feature = "databases", unix))]
    pub(super) fn received(family: &Family, registration: &str, emission: &str) -> Self {
        Self {
            family: family.clone(),
            correlation: Some((registration.into(), emission.into())),
        }
    }
}

#[derive(Default)]
pub(super) struct Catalog {
    tickets: BTreeSet<String>,
    inputs: BTreeMap<Target, (Shape, bool)>,
    requests: BTreeMap<Target, Responses>,
    owners: BTreeMap<Target, Target>,
}
impl Catalog {
    // One nominal contract must retain its role and payload layout across waits.
    pub(super) fn register(
        &mut self,
        contract: &Target,
        shape: &Shape,
        family: Option<&Family>,
    ) -> Check<()> {
        if let Some(f) = family
            && !self.tickets.insert(f.ticket.clone())
        {
            return Err("duplicate request obligation producer".into());
        }
        self.protocol(contract, shape, family.map(|f| &f.outcomes))
    }

    pub(super) fn protocol(
        &mut self,
        contract: &Target,
        shape: &Shape,
        responses: Option<&Responses>,
    ) -> Check<()> {
        if self.owners.contains_key(contract)
            || self
                .inputs
                .insert(contract.clone(), (shape.clone(), responses.is_some()))
                .is_some_and(|(prior, role)| prior != *shape || role != responses.is_some())
        {
            return Err("inconsistent request payload or role".into());
        }
        let Some(outcomes) = responses else {
            return Ok(());
        };
        if self
            .requests
            .insert(contract.clone(), outcomes.clone())
            .is_some_and(|prior| prior != *outcomes)
        {
            return Err("inconsistent response family".into());
        }
        for answer in outcomes.values() {
            if self.inputs.contains_key(&answer.contract)
                || self
                    .owners
                    .insert(answer.contract.clone(), contract.clone())
                    .is_some_and(|prior| prior != *contract)
            {
                return Err("reply contract belongs to another request".into());
            }
        }
        Ok(())
    }
}

pub(super) struct Reply {
    pub(super) contract: Target,
    pub(super) ticket: String,
    pub(super) payload: String,
    pub(super) next: String,
}
impl Reply {
    pub(super) fn discharge<T>(&self, env: &mut Environment<T>) -> Check<(Obligation, String)> {
        let debt = env
            .obligations
            .remove(&self.ticket)
            .ok_or("unavailable or discharged reply obligation")?;
        let (outcome, answer) = debt
            .family
            .outcomes
            .iter()
            .find(|(_, a)| a.contract == self.contract)
            .ok_or("reply contract does not belong to this request")?;
        let (kind, _, _) = env.resolve(&self.payload)?;
        expect(kind.clone(), Kind::Object(Box::new(answer.shape.clone())))?;
        let name = outcome.clone();
        Ok((debt, name))
    }

    #[cfg(all(feature = "databases", unix))]
    pub(super) fn emit(&self, env: &mut Environment<Value>) -> Check<Json> {
        let (debt, outcome) = self.discharge(env)?;
        let (registration, emission) =
            debt.correlation.ok_or("missing inbound request identity")?;
        let shape = &debt.family.outcomes[&outcome].shape;
        let (_, _, Value::Object(row)) = env.resolve(&self.payload)? else {
            return Err("expected reply record".into());
        };
        let payload = record(shape, row)?;
        shape.decode_reply(&payload)?;
        Ok(
            serde_json::json!({"registration":registration,"requestEmission":emission,
            "requestContract":debt.family.request,"contract":self.contract,"outcome":outcome,"payload":payload}),
        )
    }
}

#[cfg(all(feature = "databases", unix))]
pub(super) fn record(shape: &Shape, row: &Row) -> Check<Json> {
    let mut result = serde_json::Map::new();
    for ((name, kind), v) in shape.0.iter().zip(row) {
        let field = match (kind, v) {
            (Kind::Object(child), Value::Object(r)) => record(child, r)?,
            (Kind::Collection(child), Value::Records(rows)) => Json::Array(
                rows.iter()
                    .map(|r| record(child, r))
                    .collect::<Check<_>>()?,
            ),
            _ => serde_json::to_value(v).map_err(|e| e.to_string())?,
        };
        result.insert(name.clone(), field);
    }
    Ok(Json::Object(result))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn target(id: &str) -> Target {
        Target {
            id: id.into(),
            revision: 1,
        }
    }
    fn nested() -> Shape {
        let item = Shape(vec![("count".into(), Kind::Integer)]);
        Shape(vec![("lines".into(), Kind::Collection(Box::new(item)))])
    }
    fn family(request: &str, ticket: &str) -> Family {
        Family::prepare(
            ticket.into(),
            target(request),
            vec![Response {
                contract: target("accepted"),
                outcome: "accepted".into(),
                payload: nested(),
            }],
        )
        .unwrap()
    }

    #[test]
    fn contract_ownership_and_producers_are_unique_across_waits() {
        let mut catalog = Catalog::default();
        let f = family("check", "first");
        catalog.register(&f.request, &nested(), Some(&f)).unwrap();
        assert!(catalog.register(&f.request, &nested(), Some(&f)).is_err());
        let other = family("different", "second");
        assert!(
            catalog
                .register(&other.request, &nested(), Some(&other))
                .is_err()
        );
        assert!(catalog.register(&f.request, &nested(), None).is_err());
    }

    #[cfg(all(feature = "databases", unix))]
    #[test]
    fn nested_reply_from_an_independent_binding_consumes_only_its_ticket() {
        let mut env = Environment::default();
        let f = family("check", "first");
        let value = serde_json::json!({"lines":[{"count":12}]});
        env.bind(
            "answer",
            &Kind::Object(Box::new(nested())),
            None,
            nested().decode_reply(&value).unwrap(),
        )
        .unwrap();
        for ticket in ["first", "second"] {
            env.obligations.insert(
                ticket.into(),
                Obligation::received(&family("check", ticket), "reg", ticket),
            );
        }
        let reply = Reply {
            contract: target("accepted"),
            ticket: f.ticket,
            payload: "answer".into(),
            next: "done".into(),
        };
        let response = reply.emit(&mut env).unwrap();
        assert_eq!(response["payload"], value);
        assert_eq!(response["requestEmission"], "first");
        assert!(reply.emit(&mut env).is_err());
        assert!(env.obligations.contains_key("second"));
    }
}
