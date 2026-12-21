//! The only permitted back edge is a repeated decision with the exact same
//! policy and targets. Ordinary continuations still have single ownership.
use super::*;
use crate::plan::application::check_target;
use crate::plan::codec::process::{Repeat, ValuePath};

#[derive(PartialEq, Eq)]
enum Source {
    Input(usize),
    State,
}

fn resolve(input: &Shape, state: Option<(&str, &Kind)>, path: &ValuePath) -> Check<(Source, Kind)> {
    if let (Some((name, kind)), []) = (state, path.fields.as_slice())
        && path.binding == name
    {
        return Ok((Source::State, kind.clone()));
    }
    if let [field] = path.fields.as_slice()
        && path.binding == "input"
    {
        let (index, kind) = input.resolve(field)?;
        if matches!(kind, Kind::Flag | Kind::Integer | Kind::Text) {
            return Ok((Source::Input(index), kind));
        }
    }
    Err("expected a scalar input field or recurrence state".into())
}

#[derive(PartialEq, Eq)]
pub(super) struct Plan {
    spec: Repeat,
    guard: Source,
    progress: Source,
    state: Option<(Source, Source)>,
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
            Some(resolve(input, None, &state.initial)?)
        } else {
            None
        };
        let binding = policy
            .state
            .as_ref()
            .zip(initial.as_ref())
            .map(|(s, (_, kind))| (s.output.name.as_str(), kind));
        let (guard, kind) = resolve(input, binding, &policy.continue_when)?;
        expect(kind, Kind::Flag)?;
        let (progress, kind) = resolve(input, binding, &policy.progress)?;
        let state = if let (Some(s), Some((start, ty))) = (&policy.state, initial) {
            let (next, next_kind) = resolve(input, Some((&s.output.name, &ty)), &s.next)?;
            expect(next_kind, ty.clone())?;
            if matches!(progress, Source::State) && s.output.schema != policy.progress_contract {
                return Err("state and progress contracts differ".into());
            }
            if s.output.schema == policy.progress_contract {
                expect(kind, ty)?;
            }
            Some((start, next))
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

    pub(super) fn validate(&self, blocks: &BTreeMap<String, Node>) -> Check<()> {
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
        if blocks.len() != targets.len()
            || [&s.completed, &s.exhausted, &s.stalled]
                .iter()
                .any(|edge| !matches!(blocks[&edge.target], Node::Exit { .. }))
        {
            return Err("recurrence requires three terminal exits and one body".into());
        }
        let mut pending = vec![&blocks[&s.again.target]];
        let mut returns = false;
        while let Some(node) = pending.pop() {
            match node {
                Node::Decide(Test::Task(_) | Test::Predicate(_), yes, no) => {
                    pending.extend([yes.as_ref(), no.as_ref()])
                }
                Node::Exit { .. } => (),
                Node::External(effect) if matches!(effect.as_ref(),External::Repeat(other) if other.as_ref() == self) => {
                    returns = true
                }
                _ => return Err("invalid recurrence body or mismatched back edge".into()),
            }
        }
        if !returns {
            return Err("missing recurrence back edge".into());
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
        fn read(&self, input: &Row, source: &Source) -> Value {
            match source {
                Source::Input(i) => input[*i].clone(),
                Source::State => self.state.clone().expect("validated state binding"),
            }
        }

        // Mirror ExecuteRecurrence: evaluate paths against the old binding.
        // Initialization is free. Only committed repeat transfers spend fuel.
        pub(in super::super) fn decide<'a>(&mut self, plan: &'a Plan, input: &Row) -> Decision<'a> {
            let spec = &plan.spec;
            let policy = &spec.policy;
            if let Some((initial, _)) = &plan.state
                && self.state.is_none()
            {
                self.state = Some(self.read(input, initial));
                return Decision::Start(&spec.again.target);
            }
            let next = plan.state.as_ref().map(|(_, next)| self.read(input, next));
            let enabled = self.read(input, &plan.guard) == Value::Flag(true);
            let progress = self.read(input, &plan.progress);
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
            cursor.decide(&plan, &row),
            Decision::Start("body")
        ));
        for progress in [10, 11] {
            let Decision::Cut("body", checkpoint) = cursor.decide(&plan, &row) else {
                panic!()
            };
            assert_eq!(checkpoint["progress"], progress);
            assert_eq!(checkpoint["unchanged"], 0);
        }
        assert!(matches!(
            cursor.decide(&plan, &row),
            Decision::Exit("limit")
        ));
        let disabled = vec![Value::Flag(false), Value::Integer(10), Value::Integer(11)];
        assert!(matches!(
            cursor.decide(&plan, &disabled),
            Decision::Exit("ok")
        ));
    }
}
