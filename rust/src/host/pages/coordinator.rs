//! Finite work on page checkpoints. The authoritative checkpoint is the
//! provider's atomic commit, never the process-local counters below.
use crate::KeyedEvaluator;
use serde_json::Value;

/// One consistent projection input with the exclusive right or revision
/// needed to commit it. Dropping the writer must leave work pending.
pub struct PageSnapshot<W, K = String> {
    /// Stable page identity to replace, even if projection yields no rows.
    pub key: K,
    /// Source partition for the admitted query.
    pub partition: String,
    /// Complete input records for this key at the acquired revision.
    pub rows: Value,
    /// Commit handle tied to the same revision as the inputs.
    pub writer: W,
}

/// Only a proven source checkpoint conflict is retryable. External writes may already be visible.
#[derive(Debug, PartialEq, Eq)]
pub enum PageCommit {
    /// The source acknowledged the replacement and its checkpoint.
    Applied,
    /// The revision changed before commit. Reacquire the snapshot before retrying.
    Conflict,
}

/// Replace one complete page and retire only its observed work atomically.
/// An unknown commit outcome is an error, never a conflict.
pub trait PageWriter<K = String> {
    /// Adapter failure, including uncertain commit outcomes.
    type Error;
    /// Commit this replacement against the acquired source revision.
    fn commit(
        self,
        key: K,
        body: Value,
    ) -> impl Future<Output = Result<PageCommit, Self::Error>> + Send;
}

/// Acquire the next pending key and its input in a consistent source snapshot.
/// The writer may borrow a transaction from the source until commit or drop.
pub trait PageSource<K = String> {
    /// Source error type that also accepts evaluation diagnostics.
    type Error: From<String>;
    /// Single-use commit handle for the lifetime of the acquired snapshot.
    type Writer<'a>: PageWriter<K, Error = Self::Error> + Send
    where
        Self: 'a;
    /// Read the next complete snapshot, returning None when no work is pending.
    fn acquire(
        &mut self,
    ) -> impl Future<Output = Result<Option<PageSnapshot<Self::Writer<'_>, K>>, Self::Error>> + Send;
}

/// Per invocation limits. The conflict allowance is shared across all keys.
/// An invocation performs at most max_commits + max_conflicts acquisitions
/// when productive, plus one final check for exhaustion or contention.
#[derive(Clone, Copy)]
pub struct PageSchedule {
    /// Upper limit on acknowledged page replacements.
    pub max_commits: std::num::NonZeroUsize,
    /// Maximum number of fresh acquisitions after a revision conflict.
    pub max_conflicts: usize,
}

impl Default for PageSchedule {
    fn default() -> Self {
        Self {
            max_commits: std::num::NonZeroUsize::new(512).unwrap(),
            max_conflicts: 3,
        }
    }
}

/// A bounded slice may finish without observing an empty queue. Only an
/// explicit empty read sets idle. Concurrent arrivals can make it stale.
#[derive(Default, Debug, PartialEq, Eq, serde::Serialize)]
pub struct PageProgress {
    /// Number of acknowledged page commits.
    pub completed: usize,
    /// Number of observed source revision conflicts.
    pub conflicts: usize,
    /// Whether the final acquisition found no pending work.
    pub idle: bool,
}

impl PageSchedule {
    /// Stop after one acknowledged source commit, retaining the conflict allowance.
    pub fn one() -> Self {
        Self {
            max_commits: std::num::NonZeroUsize::MIN,
            ..Self::default()
        }
    }

    /// Use a String for a single text argument or a named object for typed keys.
    /// The writer receives the original key, never a display or transport encoding.
    /// Evaluate every fresh snapshot with the admitted keyed computation. A failed
    /// evaluation drops the writer without acknowledging even an empty page.
    /// # Errors
    /// Stops on source, projection or commit errors, or exhausted retries.
    pub async fn publish<K: Into<Value> + Clone, S: PageSource<K>>(
        &self,
        model: &KeyedEvaluator,
        source: &mut S,
    ) -> Result<PageProgress, S::Error> {
        self.run(async || {
            let Some(PageSnapshot {
                key,
                partition,
                rows,
                writer,
            }) = source.acquire().await?
            else {
                return Ok(None);
            };
            let body = match key.clone().into() {
                Value::String(text) => model.project(&partition, text, rows)?,
                args => model.project_key(&partition, args, rows)?,
            };
            writer.commit(key, body).await.map(Some)
        })
        .await
    }

    /// Run bounded maintenance batches. Each call must independently acquire
    /// pending work. None means empty, Applied means a durable checkpoint.
    /// # Errors
    /// Propagates failures immediately. Only explicit conflicts are retried.
    pub async fn run<E: From<String>>(
        &self,
        mut attempt: impl AsyncFnMut() -> Result<Option<PageCommit>, E>,
    ) -> Result<PageProgress, E> {
        let mut progress = PageProgress::default();
        while progress.completed < self.max_commits.get() {
            match attempt().await? {
                None => {
                    progress.idle = true;
                    break;
                }
                Some(PageCommit::Applied) => progress.completed += 1,
                Some(PageCommit::Conflict) => {
                    if progress.conflicts == self.max_conflicts {
                        return Err(format!(
                            "stale revision: exhausted {} retries after {} commits",
                            progress.conflicts, progress.completed
                        )
                        .into());
                    }
                    progress.conflicts += 1;
                    tokio::task::yield_now().await;
                }
            }
        }
        Ok(progress)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[tokio::test]
    async fn conflict_reacquires_and_work_limits_are_resumable() {
        let plan = PageSchedule {
            max_commits: 1.try_into().unwrap(),
            max_conflicts: 1,
        };
        let mut steps = [Some(PageCommit::Conflict), Some(PageCommit::Applied), None].into_iter();
        let mut attempt = async || Ok::<_, String>(steps.next().unwrap());
        let first = plan.run(&mut attempt).await.unwrap();
        assert_eq!(
            first,
            PageProgress {
                completed: 1,
                conflicts: 1,
                idle: false
            }
        );
        assert!(plan.run(&mut attempt).await.unwrap().idle);
    }
    #[tokio::test]
    async fn no_blind_retry_and_no_unbounded_contention() {
        let mut calls = 0;
        let plan = PageSchedule::default();
        let result = plan
            .run(async || {
                calls += 1;
                Ok::<_, String>(Some(PageCommit::Conflict))
            })
            .await;
        assert!(result.unwrap_err().contains("exhausted"));
        assert_eq!(calls, plan.max_conflicts + 1);
        calls = 0;
        let result = plan
            .run(async || {
                calls += 1;
                Err(String::from("unknown commit"))
            })
            .await;
        assert_eq!(result.unwrap_err(), "unknown commit");
        assert_eq!(calls, 1);
    }
}
