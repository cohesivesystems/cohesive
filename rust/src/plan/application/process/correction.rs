//! A keyed finalizer corrects one accepted entry command per occurrence.
//! Reject ambiguous declines and later writes before any row can run.
use super::*;
use crate::plan::codec::process::{Effect, Ownership};

#[cfg_attr(not(all(unix, feature = "databases")), allow(dead_code))]
pub(super) struct Correction {
    operation: usize,
    fields: Vec<usize>,
    declined: String,
}

fn command<'a>(
    program: &'a Prepared,
    linker: &Linker,
) -> Check<(&'a Node, &'a Node, usize, usize)> {
    let Node::Decide(Test::Task(0), yes, no) = &program.entry else {
        return Err("expected a single entry command".into());
    };
    let [step] = program.steps.as_slice() else {
        return Err("only one child write can be compensated".into());
    };
    let op = &linker.ops[step.operation];
    if !matches!(op.action, Action::Command(_)) {
        return Err("expected entry transition".into());
    }
    Ok((yes, no, op.root, step.key.ok_or("missing correction key")?))
}

impl Correction {
    pub(super) fn link(parent: &Prepared, linker: &Linker, effect: Effect) -> Check<Self> {
        let Effect::CancellationFinalizer { child } = effect else {
            return Err("expected cancellation finalizer".into());
        };
        if child.contract.id != "cohesive/keyed-compensation"
            || child.contract.revision != 1
            || child.cancellation != Ownership::Propagate
        {
            return Err("unsupported keyed compensation contract".into());
        }
        let pass = parent.partition()?;
        let Node::Child { step, accepted, .. } = &pass.action.entry else {
            return Err("finalizer requires keyed children".into());
        };
        let Action::Workflow(forward) = &linker.ops[pass.action.steps[*step].operation].action
        else {
            return Err("missing forward child".into());
        };
        let (yes, no, root, key) = command(forward, linker)?;
        let Node::Exit {
            outcome: declined,
            failed: false,
        } = no
        else {
            return Err("expected terminal entry decline".into());
        };
        // A refusal must be distinguishable from every result after a write,
        // even when only the child's compacted terminal result survives.
        if declined == accepted
            || !matches!(yes, Node::Wait(_) | Node::Exit { .. })
            || std::iter::once(yes)
                .chain(forward.blocks.values())
                .any(|block| {
                    block
                        .stop(
                            &|n| matches!(n,Node::Exit{outcome,failed:false} if outcome==declined),
                        )
                        .is_some()
                })
        {
            return Err("ambiguous child compensation receipt".into());
        }
        let operation = linker.resolve(child.process)?;
        let Action::Workflow(undo) = &linker.ops[operation].action else {
            return Err("expected a cleanup workflow".into());
        };
        let (ok, err, owner, slot) = command(undo, linker)?;
        if !matches!(ok,Node::Exit{outcome,failed:false} if outcome==&child.returned)
            || !matches!(err,Node::Exit{outcome,failed:true} if outcome==&child.failed)
            || child.returned == child.failed
            || !undo.blocks.is_empty()
        {
            return Err("cleanup workflow does not match its terminal contract".into());
        }
        let fields: Vec<usize> = undo
            .input
            .0
            .iter()
            .map(|field| {
                forward
                    .input
                    .0
                    .iter()
                    .position(|f| f == field)
                    .ok_or("cleanup input must project the child input")
            })
            .collect::<Result<_, _>>()?;
        if owner != root || fields.get(slot) != Some(&key) {
            return Err("cleanup must address the same entity key".into());
        }
        Ok(Self {
            operation,
            fields,
            declined: declined.clone(),
        })
    }

    #[cfg(all(unix, feature = "databases"))]
    pub(super) fn bind<'a>(
        &self,
        app: &'a Application,
        children: &[Request<'_>],
    ) -> Check<Vec<Request<'a>>> {
        let Action::Workflow(program) = &app.ops[self.operation].action else {
            unreachable!()
        };
        children
            .iter()
            .map(|child| {
                let input: Row = self
                    .fields
                    .iter()
                    .map(|i| child.input[*i].clone())
                    .collect();
                if let Some(check) = &program.validation {
                    check.check_row(&input)?;
                }
                program.bind_row(app, input)
            })
            .collect()
    }
}

#[cfg(unix)]
impl Prepared {
    pub(crate) fn has_correction(&self) -> bool {
        self.correction.is_some()
    }
}

#[cfg(all(unix, feature = "databases"))]
impl Work<'_> {
    // Completed batches of a running parent necessarily succeeded. Within
    // the active batch, only unstarted children and entry declines lack writes.
    pub(crate) fn corrections(&self, active: Option<&[Option<ChildStep>]>) -> Check<Vec<usize>> {
        let correction = self
            .request
            .program
            .correction
            .as_ref()
            .ok_or("no keyed cancellation contract")?;
        if self.terminal.is_some() {
            return Err("parent already terminal".into());
        }
        let mut positions: Vec<usize> = self.batches[..self.completed]
            .iter()
            .flatten()
            .copied()
            .collect();
        if let Some(results) = active {
            for (&i, step) in self.batches[self.completed].iter().zip(results) {
                match step {
                    None => (),
                    Some(ChildStep::Returned(name, false)) if name == &correction.declined => (),
                    Some(_) => positions.push(i),
                }
            }
        }
        positions.reverse();
        Ok(positions)
    }

    pub(crate) async fn correct(
        &self,
        position: usize,
        app: &Application,
        apply: impl Fn(usize, &str, Option<&Row>) -> Check<bool> + Sync,
    ) -> Check<(String, bool)> {
        let child = self
            .corrections
            .get(position)
            .ok_or("missing bound correction")?;
        let (name, failed) = child
            .run(
                app,
                apply,
                |_, _| std::future::ready(Err("unexpected cleanup query".into())),
                std::convert::identity,
            )
            .await?;
        Ok((name.to_owned(), failed))
    }
}
