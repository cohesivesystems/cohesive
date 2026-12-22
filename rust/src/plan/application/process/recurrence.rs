//! The only permitted back edge is a repeated decision with the exact same
//! policy and targets. Ordinary continuations still have single ownership.
use super::*;
use crate::plan::application::check_target;
use crate::plan::codec::process::{Repeat, ValuePath};

#[derive(PartialEq, Eq)]
enum Source {
    Input(usize),
    State,
    Result(String),
}

fn resolve(
    input: &Shape,
    state: Option<(&str, &Kind)>,
    path: &ValuePath,
) -> Check<(Source, Option<Kind>)> {
    if let (Some((name, kind)), []) = (state, path.fields.as_slice())
        && path.binding == name
    {
        return Ok((Source::State, Some(kind.clone())));
    }
    if let [field] = path.fields.as_slice()
        && path.binding == "input"
    {
        let (index, kind) = input.resolve(field)?;
        if matches!(kind, Kind::Flag | Kind::Integer | Kind::Text) {
            return Ok((Source::Input(index), Some(kind)));
        }
    }
    if state.is_some()
        && path.fields.is_empty()
        && path.binding != "input"
        && valid_id(&path.binding)
    {
        return Ok((Source::Result(path.binding.clone()), None));
    }
    Err("expected a scalar input field, bound result or recurrence state".into())
}

#[derive(PartialEq, Eq)]
pub(super) struct Plan {
    spec: Repeat,
    guard: Source,
    progress: Source,
    state: Option<(Source, Source, Kind)>,
}

impl Plan {
    pub(super) fn compile(input: &Shape, spec: Repeat) -> Check<Self> {
        let policy = &spec.policy;
        if !(1..=suspension::MAX_BLOCKS as u64).contains(&policy.max_occurrences)
            || policy.max_unchanged >= policy.max_occurrences
        {
            return Err("invalid recurrence budgets".into());
        }
        check_target(&policy.progress_contract)?;
        let initial = if let Some(state) = &policy.state {
            check_target(&state.output.schema)?;
            if !valid_id(&state.output.name) || state.output.name == "input" {
                return Err("invalid recurrence binding".into());
            }
            let (source, kind) = resolve(input, None, &state.initial)?;
            Some((source, kind.ok_or("initial state requires a direct field")?))
        } else {
            None
        };
        let binding = policy
            .state
            .as_ref()
            .zip(initial.as_ref())
            .map(|(s, (_, kind))| (s.output.name.as_str(), kind));
        let (guard, kind) = resolve(input, binding, &policy.continue_when)?;
        if let Some(k) = kind {
            expect(k, Kind::Flag)?;
        }
        let (progress, kind) = resolve(input, binding, &policy.progress)?;
        let state = if let (Some(s), Some((start, ty))) = (&policy.state, initial) {
            let (next, next_kind) = resolve(input, Some((&s.output.name, &ty)), &s.next)?;
            if let Some(k) = next_kind {
                expect(k, ty.clone())?;
            }
            if matches!(progress, Source::State) && s.output.schema != policy.progress_contract {
                return Err("state and progress contracts differ".into());
            }
            if s.output.schema == policy.progress_contract
                && let Some(kind) = kind
            {
                expect(kind, ty.clone())?;
            }
            Some((start, next, ty))
        } else {
            None
        };
        Ok(Self {
            spec,
            guard,
            progress,
            state,
        })
    }

    // Every path returning to the decision must supply all its inputs.
    // Receipts also carry the exact contract supplied by the request.
    fn check_results(&self, available: &Environment) -> Check<()> {
        let policy = &self.spec.policy;
        let check = |source: &Source,
                     expected: Option<&Kind>,
                     contract: Option<&Target>|
         -> Check<()> {
            if let Source::Result(name) = source {
                let (kind, schema, _) = available.resolve(name)?;
                kind.scalar()?;
                if expected.is_some_and(|k| k != kind) || (schema.is_some() && schema != contract) {
                    return Err(format!("recurrence result type mismatch for {name}"));
                }
            }
            Ok(())
        };
        check(&self.guard, Some(&Kind::Flag), None)?;
        if let (Some((_, next, kind)), Some(state)) = (&self.state, &policy.state) {
            check(next, Some(kind), Some(&state.output.schema))?;
            check(
                &self.progress,
                (state.output.schema == policy.progress_contract).then_some(kind),
                Some(&policy.progress_contract),
            )?;
        }
        Ok(())
    }

    pub(super) fn validate(
        &self,
        blocks: &BTreeMap<String, Node>,
        steps: &[Step],
        input: &Shape,
    ) -> Check<()> {
        let s = &self.spec;
        let mut targets = BTreeSet::new();
        for edge in [&s.again, &s.completed, &s.exhausted, &s.stalled] {
            if edge.output.is_some()
                || !targets.insert(&edge.target)
                || !blocks.contains_key(&edge.target)
            {
                return Err("expected four distinct recurrence targets without bindings".into());
            }
        }
        if [&s.completed, &s.exhausted, &s.stalled]
            .iter()
            .any(|edge| !matches!(blocks[&edge.target], Node::Exit { .. }))
        {
            return Err("recurrence requires terminal exits".into());
        }
        let mut names = BTreeSet::from(["input"]);
        if let Some(state) = &s.policy.state {
            names.insert(&state.output.name);
        }
        let mut pending = vec![(&blocks[&s.again.target], Environment::default(), 0u64)];
        let mut returns = false;
        while let Some((node, mut available, calls)) = pending.pop() {
            match node {
                Node::Decide(
                    test @ (Test::Task(_) | Test::Predicate(_) | Test::Bound(_)),
                    yes,
                    no,
                ) => {
                    pending.push((no, available.clone(), calls));
                    if let Test::Task(slot) = test {
                        let step = &steps[*slot];
                        if let Some(c) = &step.projection
                            && !names.insert(&c.name)
                        {
                            return Err("duplicate recurrence binding".into());
                        }
                        available.success(step, input)?;
                    } else if let Test::Bound(expr) = test {
                        expr.link(&available, input, Kind::Flag)?;
                    }
                    pending.push((yes, available, calls));
                }
                Node::Exit { .. } => (),
                Node::External(effect) => match effect.as_ref() {
                    External::Transfer(target) => {
                        if !targets.insert(target) {
                            return Err("shared or cyclic recurrence continuation".into());
                        }
                        pending.push((
                            blocks
                                .get(target)
                                .ok_or("missing recurrence continuation")?,
                            available,
                            calls,
                        ));
                    }
                    External::Repeat(other) if other.as_ref() == self => {
                        self.check_results(&available)?;
                        returns = true;
                    }
                    External::Request {
                        settled,
                        schema,
                        yes,
                        no,
                        ..
                    } => {
                        let accepted = &yes.next.target;
                        let refused = &no.next.target;
                        if !targets.insert(accepted)
                            || !targets.insert(refused)
                            || !matches!(blocks.get(refused), Some(Node::Exit { failed: true, .. }))
                            || !names.insert(settled)
                        {
                            return Err("invalid recurrence request edges or binding".into());
                        }
                        // A stateful body also executes once on initialization.
                        let passes = s.policy.max_occurrences + u64::from(self.state.is_some());
                        if s.policy.max_occurrences + passes * (calls + 1)
                            > suspension::MAX_BLOCKS as u64
                        {
                            return Err("recurrence effect budget exceeded".into());
                        }
                        available.bind(settled, &Kind::Text, Some(schema), ())?;
                        pending.push((
                            blocks
                                .get(accepted)
                                .ok_or("missing recurrence acceptance")?,
                            available,
                            calls + 1,
                        ));
                    }
                    _ => return Err("invalid recurrence effect or mismatched back edge".into()),
                },
                _ => return Err("invalid recurrence body".into()),
            }
        }
        if !returns || targets.len() != blocks.len() {
            return Err("missing recurrence return or unreachable block".into());
        }
        Ok(())
    }
}

#[cfg(all(feature = "databases", unix))]
mod runtime {
    use super::*;

    #[derive(Default, serde::Serialize)]
    pub(in super::super) struct Cursor {
        repeats: u64,
        unchanged: u64,
        progress: Option<Value>,
        state: Option<Value>,
    }

    pub(in super::super) enum Decision<'a> {
        Start(&'a str),
        Cut(&'a str, Json),
        Exit(&'a str),
    }

    impl Cursor {
        fn read(&self, input: &Row, frame: &Frame, source: &Source) -> Value {
            match source {
                Source::Input(i) => input[*i].clone(),
                Source::Result(name) => frame
                    .results
                    .resolve(name)
                    .expect("validated result")
                    .2
                    .clone(),
                Source::State => self.state.clone().expect("validated state binding"),
            }
        }

        // Mirror ExecuteRecurrence: evaluate paths against the old binding.
        // Initialization is free. Only committed repeat transfers spend fuel.
        pub(in super::super) fn decide<'a>(
            &mut self,
            plan: &'a Plan,
            input: &Row,
            frame: &Frame,
        ) -> Decision<'a> {
            let spec = &plan.spec;
            let policy = &spec.policy;
            if let Some((initial, _, _)) = &plan.state
                && self.state.is_none()
            {
                self.state = Some(self.read(input, frame, initial));
                return Decision::Start(&spec.again.target);
            }
            let next = plan
                .state
                .as_ref()
                .map(|(_, next, _)| self.read(input, frame, next));
            let enabled = self.read(input, frame, &plan.guard) == Value::Flag(true);
            let progress = self.read(input, frame, &plan.progress);
            self.state = next;
            if !enabled {
                return Decision::Exit(&spec.completed.target);
            }
            if self.repeats >= policy.max_occurrences {
                return Decision::Exit(&spec.exhausted.target);
            }
            self.unchanged = if self.progress.as_ref() == Some(&progress) {
                self.unchanged + 1
            } else {
                0
            };
            if self.unchanged > policy.max_unchanged {
                return Decision::Exit(&spec.stalled.target);
            }
            self.progress = Some(progress);
            self.repeats += 1;
            Decision::Cut(&spec.again.target, serde_json::json!(self))
        }
    }
}
#[cfg(all(feature = "databases", unix))]
pub(super) use runtime::{Cursor, Decision};

#[cfg(all(test, feature = "databases", unix))]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn changed_progress_resets_stall_count_and_completion_precedes_exhaustion() {
        let input = Shape(vec![
            ("enabled".into(), Kind::Flag),
            ("before".into(), Kind::Integer),
            ("after".into(), Kind::Integer),
        ]);
        let spec = serde_json::from_value(json!({
            "again":{"output":null,"target":"body"},"completed":{"output":null,"target":"ok"},
            "exhausted":{"output":null,"target":"limit"},"stalled":{"output":null,"target":"stuck"},
            "policy":{
                "maxOccurrences":2,"maxUnchanged":0,
                "continueWhen":{"binding":"input","fields":["enabled"]},
                "progress":{"binding":"cursor","fields":[]},
                "progressContract":{"id":"cursor","revision":1},
                "state":{
                    "initial":{"binding":"input","fields":["before"]},
                    "next":{"binding":"input","fields":["after"]},
                    "output":{"name":"cursor","schema":{"id":"cursor","revision":1}}
                }
            }
        }))
        .unwrap();
        let plan = Plan::compile(&input, spec).unwrap();
        let row = vec![Value::Flag(true), Value::Integer(10), Value::Integer(11)];
        let mut cursor = Cursor::default();
        assert!(matches!(
            cursor.decide(&plan, &row, &Frame::default()),
            Decision::Start("body")
        ));
        for progress in [10, 11] {
            let Decision::Cut("body", checkpoint) = cursor.decide(&plan, &row, &Frame::default())
            else {
                panic!()
            };
            assert_eq!(checkpoint["progress"], progress);
            assert_eq!(checkpoint["unchanged"], 0);
        }
        assert!(matches!(
            cursor.decide(&plan, &row, &Frame::default()),
            Decision::Exit("limit")
        ));
        let disabled = vec![Value::Flag(false), Value::Integer(10), Value::Integer(11)];
        assert!(matches!(
            cursor.decide(&plan, &disabled, &Frame::default()),
            Decision::Exit("ok")
        ));
    }
}
