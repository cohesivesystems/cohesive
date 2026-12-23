//! A bounded request owns its projected payload and a disjoint continuation
//! for every declared response. The timeout never binds a business result.
use super::*;
use crate::plan::codec::process::{Continuation, Outcome, Response, ValuePath};

#[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
pub(super) struct Plan {
    address: Option<usize>,
    shape: Shape,
    args: Vec<Formula>,
    contract: Target,
    responses: inbound::Responses,
    routes: BTreeMap<String, Continuation>,
    cancellation: BTreeMap<String, String>,
    pub(super) within_ms: u64,
    expired: String,
}

impl Plan {
    pub(super) fn compile(input: &Shape, flow: Flow) -> Check<Self> {
        let Flow::Exchange {
            contract,
            target,
            payload,
            arguments,
            within_ms,
            expired,
            branches,
        } = flow
        else {
            unreachable!()
        };
        super::super::check_target(&contract)?;
        if !(1..=86_400_000).contains(&within_ms) || expired.output.is_some() {
            return Err("invalid bounded request timeout".into());
        }
        let address = target
            .map(|p: ValuePath| -> Check<usize> {
                let [field] = p.fields.as_slice() else {
                    return Err("expected request registration field".into());
                };
                if p.binding != "input" {
                    return Err("expected input registration".into());
                }
                let (slot, kind) = input.resolve(field)?;
                expect(kind, Kind::Text)?;
                Ok(slot)
            })
            .transpose()?;
        payload.validate_reply(1)?;
        if !payload
            .0
            .iter()
            .map(|(n, _)| n)
            .eq(arguments.iter().map(|(n, _)| n))
        {
            return Err("request arguments disagree with contract".into());
        }
        let args = arguments
            .into_iter()
            .map(|(_, e)| Formula::new(e))
            .collect();
        let mut responses = Vec::new();
        let mut routes = BTreeMap::new();
        let mut cancellation = BTreeMap::new();
        for Outcome {
            case_id,
            next,
            reply,
            on_cancellation,
        } in branches
        {
            let binding = next.output.as_ref().ok_or("missing response binding")?;
            if binding.schema == contract {
                return Err("unsupported response contract".into());
            }
            if let Some(route) = on_cancellation {
                if route.output != next.output || route.target == next.target {
                    return Err(
                        "cancellation must bind the same typed response on a distinct edge".into(),
                    );
                }
                cancellation.insert(case_id.clone(), route.target);
            }
            responses.push(Response {
                contract: binding.schema.clone(),
                outcome: case_id.clone(),
                payload: reply.ok_or("missing response layout")?,
            });
            routes.insert(case_id, next);
        }
        let responses = inbound::Family::responses(responses)?;
        if !cancellation.is_empty() && cancellation.len() != routes.len() {
            return Err("incomplete request cancellation coverage".into());
        }
        Ok(Self {
            cancellation,
            address,
            shape: payload,
            args,
            contract,
            responses,
            routes,
            within_ms,
            expired: expired.target,
        })
    }

    pub(super) fn link(
        &self,
        env: &Environment,
        input: &Shape,
        catalog: &mut inbound::Catalog,
        mut follow: impl FnMut(&str, Environment) -> Check<()>,
    ) -> Check<()> {
        catalog.protocol(&self.contract, &self.shape, Some(&self.responses))?;
        for (expr, (_, kind)) in self.args.iter().zip(&self.shape.0) {
            expr.link(env, input, kind.clone())?;
        }
        follow(&self.expired, env.clone())?;
        for (name, route) in &self.routes {
            let mut branch = env.clone();
            let shape = self.responses[name].shape.clone();
            branch.bind(
                &route.output.as_ref().unwrap().name,
                &Kind::Object(Box::new(shape)),
                None,
                (),
            )?;
            if let Some(target) = self.cancellation.get(name) {
                follow(target, branch.clone())?;
            }
            follow(&route.target, branch)?;
        }
        Ok(())
    }
}

impl Plan {
    // Called after checking uniqueness, reachability and acyclicity. A cleanup
    // may branch and issue other cancellation-aware requests. Every request
    // contributes its own recovery roots, so no normal edge is traversed here.
    pub(super) fn reconcilable(&self) -> bool {
        !self.cancellation.is_empty()
    }

    // A group owns exactly one external forward emission per member.
    // No normal edge can race another side effect against the cancellation barrier.
    pub(super) fn check_member(&self, blocks: &BTreeMap<String, Node>) -> Check<()> {
        if !self.reconcilable() || self.address.is_some() {
            return Err("expected cancellable external group request".into());
        }
        let mut nodes: Vec<_> = self.routes.values().map(|r| &blocks[&r.target]).collect();
        nodes.push(&blocks[&self.expired]);
        while let Some(node) = nodes.pop() {
            match node {
                Node::Exit { .. } => (),
                Node::Decide(Test::Predicate(_) | Test::Bound(_), a, b) => {
                    nodes.extend([a.as_ref(), b.as_ref()])
                }
                _ => return Err("forward member must settle directly at the barrier".into()),
            }
        }
        Ok(())
    }

    fn declares(&self, response: &Response) -> bool {
        self.responses
            .get(&response.outcome)
            .is_some_and(|r| r.contract == response.contract && r.shape == response.payload)
    }

    // A receipt group has one explicit commitment case. Its correction
    // is the same bounded request used on the handler's cancellation edge.
    pub(super) fn check_scoped(
        &self,
        blocks: &BTreeMap<String, Node>,
        receipt: &Response,
        ack: &Response,
    ) -> Check<()> {
        if !self.declares(receipt) {
            return Err("invalid compensation receipt".into());
        }
        let label = self
            .cancellation
            .get(&receipt.outcome)
            .ok_or("missing receipt correction")?;
        let Node::External(e) = &blocks[label] else {
            return Err("expected direct receipt correction".into());
        };
        let External::Exchange(undo) = e.as_ref() else {
            return Err("expected typed correction request".into());
        };
        let name = &self.routes[&receipt.outcome]
            .output
            .as_ref()
            .ok_or("missing receipt binding")?
            .name;
        if !undo.declares(ack)
            || undo.address.is_some()
            || !undo.args.iter().any(|a| a.forwards(name))
        {
            return Err(
                "expected external correction using its receipt and declared acknowledgement"
                    .into(),
            );
        }
        for (case, target) in &self.cancellation {
            if case != &receipt.outcome
                && !matches!(blocks[target], Node::Exit { failed: false, .. })
            {
                return Err("definitive refusal must skip reversal".into());
            }
        }
        for (case, target) in &undo.cancellation {
            let mut nodes = vec![&blocks[target]];
            while let Some(node) = nodes.pop() {
                match node {
                    Node::Exit { failed, .. } if *failed || case == &ack.outcome => (),
                    Node::Decide(Test::Predicate(_) | Test::Bound(_), a, b) => {
                        nodes.extend([a.as_ref(), b.as_ref()])
                    }
                    _ => {
                        return Err(
                            "only the declared acknowledgement can discharge a correction".into(),
                        );
                    }
                }
            }
        }
        Ok(())
    }

    pub(super) fn check_cleanup(&self, blocks: &BTreeMap<String, Node>) -> Check<()> {
        let mut nodes: Vec<_> = self
            .cancellation
            .values()
            .map(|label| &blocks[label])
            .collect();
        while let Some(node) = nodes.pop() {
            match node {
                Node::Exit { .. } => (),
                Node::Decide(Test::Predicate(_) | Test::Bound(_), yes, no) => {
                    nodes.extend([yes.as_ref(), no.as_ref()])
                }
                Node::External(e)
                    if let External::Exchange(plan) = e.as_ref()
                        && plan.reconcilable() =>
                {
                    if !matches!(blocks[&plan.expired], Node::Exit { failed: true, .. }) {
                        return Err("corrective timeout must abort cancellation".into());
                    }
                }
                _ => return Err("unsupported cancellation continuation".into()),
            }
        }
        Ok(())
    }
}

#[cfg(all(feature = "databases", unix))]
impl Plan {
    pub(super) fn targets(&self) -> impl Iterator<Item = &str> {
        std::iter::once(self.expired.as_str())
            .chain(self.routes.values().map(|r| r.target.as_str()))
            .chain(self.cancellation.values().map(String::as_str))
    }

    pub(super) fn issue(&self, input: &Row, env: &Environment<Value>) -> Check<OutboundMessage> {
        let registration = match self.address {
            None => String::new(),
            Some(slot) => match &input[slot] {
                Value::Text(s) if !s.trim().is_empty() => s.clone(),
                _ => return Err("missing local registration".into()),
            },
        };
        let row = self
            .args
            .iter()
            .map(|e| e.eval(env.row(), input))
            .collect::<Check<Row>>()?;
        let payload = inbound::record(&self.shape, &row)?;
        self.shape.decode_reply(&payload)?;
        Ok(OutboundMessage {
            registration,
            reconcilable: self.reconcilable(),
            contract: self.contract.clone(),
            shape: self.shape.clone(),
            payload,
            responses: Some(self.responses.clone()),
        })
    }

    pub(super) fn resume<'a>(
        &'a self,
        request: &OutboundMessage,
        resolution: &Json,
        issued: i64,
        previous: Option<i64>,
        cancelling: bool,
        env: &mut Environment<Value>,
    ) -> Check<(&'a str, i64)> {
        let at = resolution["at"].as_i64().ok_or("missing settlement time")?;
        let due = issued
            .checked_add(self.within_ms as i64)
            .ok_or("invalid request time")?;
        if issued <= 0 || previous.is_some_and(|t| t > issued) || at < issued {
            return Err("inconsistent request clock".into());
        }
        if at >= due {
            if resolution != &serde_json::json!({"at":at,"timeout":true}) {
                return Err("invalid request timeout".into());
            }
            return Ok((&self.expired, at));
        }
        if resolution
            .as_object()
            .is_none_or(|fields| fields.len() != 2)
        {
            return Err("ambiguous request settlement".into());
        }
        let answer = &resolution["answer"];
        let value = request.validate_answer(answer)?;
        let outcome = answer["outcome"].as_str().ok_or("missing outcome")?;
        let route = &self.routes[outcome];
        let shape = &self.responses[outcome].shape;
        env.bind(
            &route.output.as_ref().unwrap().name,
            &Kind::Object(Box::new(shape.clone())),
            None,
            value,
        )?;
        let target = if cancelling {
            self.cancellation
                .get(outcome)
                .ok_or("missing cancellation route")?
        } else {
            &route.target
        };
        Ok((target, at))
    }
}

#[cfg(all(feature = "databases", unix))]
impl OutboundMessage {
    pub(crate) fn validate_answer(&self, answer: &Json) -> Check<Value> {
        let name = answer["outcome"]
            .as_str()
            .ok_or("missing response outcome")?;
        let schema = self
            .responses
            .as_ref()
            .and_then(|f| f.get(name))
            .ok_or("undeclared response")?;
        if answer["contract"] != serde_json::json!(schema.contract)
            || answer.as_object().is_none_or(|a| a.len() != 3)
        {
            return Err("wrong response contract".into());
        }
        schema.shape.decode_reply(&answer["payload"])
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn fixture() -> Json {
        let mut vectors: Json =
            serde_json::from_str(include_str!("../../process_vectors.json")).unwrap();
        vectors["effects"]
            .as_array_mut()
            .unwrap()
            .iter_mut()
            .find(|e| e.get("exchange").is_some())
            .unwrap()
            .take()
    }

    fn prepare(node: Json) -> Check<Plan> {
        let input = Shape(vec![("order".into(), Kind::Text)]);
        let plan = Plan::compile(&input, serde_json::from_value(node).unwrap())?;
        plan.link(
            &Environment::default(),
            &input,
            &mut inbound::Catalog::default(),
            |_, _| Ok(()),
        )?;
        Ok(plan)
    }

    #[test]
    fn verify_payload_deadline_and_terminal_contracts_before_admission() {
        let node = fixture();
        prepare(node.clone()).unwrap();
        for (path, value) in [
            ("/withinMs", json!(0)),
            ("/withinMs", json!(86400001)),
            ("/arguments/0/1", json!({"lit":true})),
            ("/branches/1/caseId", json!("sent")),
            (
                "/branches/1/next/output/schema",
                node["exchange"]["branches"][0]["next"]["output"]["schema"].clone(),
            ),
            ("/branches/0/reply", json!([])),
            ("/branches/1/next/output", Json::Null),
        ] {
            let mut bad = node.clone();
            *bad["exchange"].pointer_mut(path).unwrap() = value;
            assert!(prepare(bad).is_err(), "{path}");
        }
    }

    #[cfg(all(feature = "databases", unix))]
    #[test]
    fn only_the_chosen_record_is_bound_and_the_timeout_is_exclusive() {
        let plan = prepare(fixture()).unwrap();
        let request = plan
            .issue(
                &vec![Value::Text("address".into())],
                &Environment::default(),
            )
            .unwrap();
        for (case, contract, payload, label, binding, other) in [
            (
                "sent",
                "shipping/receipt",
                json!({"number":"42"}),
                "next",
                "tracking",
                "reason",
            ),
            (
                "refused",
                "shipping/delivered",
                json!({"retry":true}),
                "no",
                "reason",
                "tracking",
            ),
        ] {
            let mut env = Environment::default();
            let mut response = json!({"at":1099,"answer":{"outcome":case,"contract":{"id":contract,"revision":1},"payload":payload}});
            assert_eq!(
                plan.resume(&request, &response, 100, None, false, &mut env)
                    .unwrap(),
                (label, 1099)
            );
            assert!(env.resolve(binding).is_ok());
            assert!(env.resolve(other).is_err());
            response["at"] = json!(1100);
            assert!(
                plan.resume(
                    &request,
                    &response,
                    100,
                    None,
                    false,
                    &mut Environment::default()
                )
                .is_err()
            );
        }
        assert_eq!(
            plan.resume(
                &request,
                &json!({"at":1100,"timeout":true}),
                100,
                None,
                false,
                &mut Environment::default()
            )
            .unwrap(),
            ("expired", 1100)
        );
    }
}
