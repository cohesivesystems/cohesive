//! A round takes one task from each active branch, in stable branch order.
//! No dependent task starts before every decision in the round is persisted.
use super::*;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum RoundPolicy {
    Await,
    Cancel,
    FailFast,
}

impl RoundPolicy {
    pub(super) fn check(
        branches: &[Branch],
        limits: &WorkLimits,
        policy: &JoinPolicy,
    ) -> Check<Self> {
        if branches.len() > 64
            || limits.maximum_parallelism > 8
            || branches.iter().map(|b| b.tasks.len()).sum::<usize>() > 256
        {
            return Err(
                "durable fork exceeds 64 branches, 8 concurrent branches or 256 tasks".into(),
            );
        }
        let mode = match (&policy.cancellation, &policy.failure) {
            (Remaining::Await, JoinFailure::ExcludeFailed) => Self::Await,
            (Remaining::Cancel, JoinFailure::ExcludeFailed) => Self::Cancel,
            (Remaining::Cancel, JoinFailure::FailFast) if policy.mode == JoinMode::All => {
                Self::FailFast
            }
            _ => return Err("unsupported durable join policy".into()),
        };
        let tasks = || branches.iter().flat_map(|b| &b.tasks);
        if tasks().any(|t| matches!(t, Task::InvokeTransition(..))) {
            if mode != Self::Await {
                return Err("write branches must await remaining work".into());
            }
            // A scan can depend on rows outside the ownership check for
            // keyed steps. Do not race it with any mutation in the group.
            if tasks().any(|t| matches!(t, Task::SomeRows(..))) {
                return Err("cannot mix catalog scans with writes in a durable fork".into());
            }
        }
        Ok(mode)
    }

    pub(super) async fn run<E: Send, F: Future<Output = Result<bool, E>> + Send>(
        self,
        branches: &[Vec<usize>],
        width: usize,
        threshold: usize,
        apply: &impl StepExecutor<E>,
        task: impl Fn(usize) -> F + Sync,
    ) -> Result<bool, E> {
        let mut pending: Vec<_> = branches.iter().map(Vec::as_slice).collect();
        let mut successes = 0;
        while !pending.is_empty() {
            let slots: Vec<_> = pending.iter().take(width).map(|branch| branch[0]).collect();
            let results = apply
                .round(&slots, async {
                    // Drain even on transport failure. A committed mutation will
                    // be recognized by its original receipt when the round retries.
                    futures_util::future::join_all(slots.iter().copied().map(&task))
                        .await
                        .into_iter()
                        .collect()
                })
                .await?;
            for (i, passed) in results.into_iter().enumerate() {
                if passed {
                    pending[i] = &pending[i][1..];
                    if pending[i].is_empty() {
                        successes += 1;
                    }
                } else if self == Self::FailFast {
                    return Ok(false);
                } else {
                    pending[i] = &[];
                }
            }
            pending.retain(|b| !b.is_empty());
            if self == Self::Cancel && successes >= threshold {
                return Ok(true);
            }
        }
        Ok(successes >= threshold)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering::SeqCst};

    #[tokio::test]
    async fn width_bounds_each_round_and_quorum_stops_new_tasks() {
        let executor = Local(|_, _: &str, _: Option<&Row>| Ok::<_, String>(false));
        let branches = vec![vec![0, 1], vec![2], vec![3], vec![4]];
        for (mode, width, expected) in [
            (RoundPolicy::Cancel, 1, 0b00111),
            (RoundPolicy::Cancel, 2, 0b01111),
            (RoundPolicy::Await, 2, 0b11111),
        ] {
            let live = AtomicUsize::new(0);
            let peak = AtomicUsize::new(0);
            let visited = AtomicUsize::new(0);
            let task = |slot| {
                let bit = 1usize << slot;
                let (live, peak, visited) = (&live, &peak, &visited);
                async move {
                    assert_eq!(visited.fetch_or(bit, SeqCst) & bit, 0);
                    peak.fetch_max(live.fetch_add(1, SeqCst) + 1, SeqCst);
                    tokio::task::yield_now().await;
                    live.fetch_sub(1, SeqCst);
                    Ok(true)
                }
            };
            assert!(
                mode.run(&branches, width, 2, &executor, task)
                    .await
                    .unwrap()
            );
            assert_eq!(live.load(SeqCst), 0);
            assert_eq!(peak.load(SeqCst), width);
            assert_eq!(visited.load(SeqCst), expected);
        }
    }

    #[tokio::test]
    async fn storage_error_dominates_rejection_and_drains_active_work() {
        let executor = Local(|_, _: &str, _: Option<&Row>| Ok::<_, String>(false));
        let completed = AtomicUsize::new(0);
        let task = |slot| {
            let completed = &completed;
            async move {
                match slot {
                    0 => Ok(false),
                    1 => Err("lost reply".to_owned()),
                    2 => {
                        tokio::task::yield_now().await;
                        completed.fetch_add(1, SeqCst);
                        Ok(true)
                    }
                    _ => panic!("started another round after an adapter fault"),
                }
            }
        };
        let result = RoundPolicy::FailFast
            .run(&[vec![0], vec![1], vec![2, 3]], 3, 3, &executor, task)
            .await;
        assert_eq!(result.unwrap_err(), "lost reply");
        assert_eq!(completed.load(SeqCst), 1);
    }
}
