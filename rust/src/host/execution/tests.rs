//! Differential traces include every possible failed operation prefix.
//! The second acquisition intentionally returns a different generation.
use super::*;
use std::cell::{Cell, RefCell};

#[derive(serde::Deserialize)]
struct Case {
    pending: bool,
    progress: String,
    later: bool,
    steps: Vec<String>,
}

struct Probe<'a> {
    case: &'a Case,
    fail_at: usize,
    generation: Cell<u32>,
    steps: RefCell<Vec<&'static str>>,
}

impl Probe<'_> {
    fn record(&self, step: &'static str) -> Result<()> {
        let mut trace = self.steps.borrow_mut();
        trace.push(step);
        if trace.len() == self.fail_at {
            return Err("interrupted".into());
        }
        Ok(())
    }
}

impl Channel for Probe<'_> {
    type State = Option<u32>;
    type Writer = u32;

    async fn acquire(&self) -> Result<(Self::State, u32)> {
        self.record("acquire")?;
        let current = self.generation.get() + 1;
        self.generation.set(current);
        let pending = match current {
            1 => self.case.pending,
            2 => self.case.later,
            _ => panic!("unbounded execution"),
        };
        Ok((pending.then_some(current), current))
    }

    async fn commit(&self, writer: u32, _: &Self::State) -> Result<()> {
        assert_eq!(writer, self.generation.get());
        self.record("commit")
    }

    fn pending(&self, state: &Self::State) -> bool {
        state.is_some()
    }

    async fn acknowledge(&self, state: &mut Self::State) -> Result<()> {
        assert_eq!(state.take(), Some(self.generation.get()));
        self.record("acknowledge")
    }
}

impl Computation<Probe<'_>> for Probe<'_> {
    type Output = u32;

    async fn compute(&self, state: &mut Option<u32>, writer: &mut u32) -> Result<Option<u32>> {
        assert!(state.is_none());
        self.record("compute")?;
        match self.case.progress.as_str() {
            "idle" => return Ok(None),
            "local" | "redeliverable" => (),
            "checkpoint" => *state = Some(*writer),
            other => panic!("unrecognized Lean progress {other}"),
        }
        Ok(Some(*writer))
    }
}

#[tokio::test]
async fn every_lean_turn_and_interruption() {
    for line in include_str!("../execution_vectors.jsonl").lines() {
        let case: Case = serde_json::from_str(line).unwrap();
        for cut in 1..=case.steps.len() + 1 {
            let probe = Probe {
                case: &case,
                fail_at: cut,
                generation: Cell::new(0),
                steps: RefCell::default(),
            };
            let result = if case.progress == "redeliverable" {
                replace(&probe, &probe, async |ticket| {
                    assert_eq!(ticket, 1);
                    probe.record("acknowledge")
                })
                .await
            } else {
                execute(&probe, &probe).await.map(|(receipt, output)| {
                    assert_eq!(receipt, None);
                    output.is_some()
                })
            };
            assert_eq!(
                probe.steps.into_inner(),
                case.steps[..cut.min(case.steps.len())],
                "{line}"
            );
            if cut <= case.steps.len() {
                assert_eq!(result.unwrap_err(), "interrupted");
            } else {
                assert_eq!(result.unwrap(), !case.pending && case.progress != "idle");
            }
        }
    }
}
