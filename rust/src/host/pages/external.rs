//! An external destination can accept writes before the source checkpoint.
//! The version must increase on every newly acquired pass, including retries.
use super::coordinator::PageCommit;
use serde_json::Value;

/// A version-fenced complete replacement, including an empty page.
/// Acknowledgement must match the key, generation and version. An ambiguous
/// reply is an error. A stale in-flight request must never win after retry.
pub trait PageDestination: Sync {
    /// Ensure a staging generation exists without exposing it.
    fn prepare(&self) -> impl Future<Output = Result<(), String>> + Send;
    /// Replace a single page and validate its acknowledgement.
    fn replace(
        &self,
        key: &str,
        body: Value,
        version: i64,
    ) -> impl Future<Output = Result<(), String>> + Send;
    /// Maximum projected pages to retain together. Existing sinks stay single-page.
    fn batch_size(&self) -> usize {
        1
    }

    /// Success acknowledges every page. Failure leaves the whole pass pending.
    fn replace_batch(
        &self,
        pages: Vec<(String, Value)>,
        version: i64,
    ) -> impl Future<Output = Result<(), String>> + Send {
        async move {
            for (key, body) in pages {
                self.replace(&key, body, version).await?;
            }
            Ok(())
        }
    }
    /// Make the staged generation readable. Must be idempotent after reply loss.
    fn promote(&self) -> impl Future<Output = Result<(), String>> + Send;
}

/// A bounded source pass. All known keys count, including clean and retired ones.
pub struct PageBatch {
    /// Known keys paired with a flag indicating pending work.
    pub keys: Vec<(String, bool)>,
    /// Maximum number of keys admitted in this pass.
    pub limit: u64,
    /// Prepare and promote a staging generation, including clean keys.
    pub initial: bool,
    /// Positive attempt version allocated by the source for every replacement.
    pub version: i64,
}

impl PageBatch {
    /// Deliver bounded batches, then fence the source before promotion and
    /// checkpoint. The fence must remain held until the checkpoint commits.
    /// The projection context can be a session. Only the fence must supply
    /// a commit handle whose drop leaves durable progress unchanged.
    /// # Errors
    /// A failed or uncertain acknowledgement stops this pass. The next pass
    /// must reload durable progress and allocate a new external version.
    pub async fn deliver<T, S, P, F, C>(
        self,
        destination: &impl PageDestination,
        mut context: T,
        mut project: impl FnMut(T, String) -> P,
        fence: impl FnOnce(T) -> F,
        checkpoint: impl FnOnce(S) -> C,
    ) -> Result<PageCommit, String>
    where
        P: Future<Output = Result<(T, Value), String>> + Send,
        F: Future<Output = Result<Option<S>, String>> + Send,
        C: Future<Output = Result<(), String>> + Send,
    {
        if self.keys.len() as u64 > self.limit {
            return Err("page key budget exceeded".into());
        }
        if self.version <= 0 {
            return Err("invalid page attempt".into());
        }
        if self.initial {
            destination.prepare().await?;
        }
        let width = destination.batch_size().clamp(1, 32);
        let mut pending = Vec::with_capacity(width);
        for (key, dirty) in self.keys {
            if self.initial || dirty {
                let (next, body) = project(context, key.clone()).await?;
                context = next;
                pending.push((key, body));
                if pending.len() == width {
                    destination
                        .replace_batch(std::mem::take(&mut pending), self.version)
                        .await?;
                }
            }
        }
        if !pending.is_empty() {
            destination.replace_batch(pending, self.version).await?;
        }
        let Some(transaction) = fence(context).await? else {
            return Ok(PageCommit::Conflict);
        };
        if self.initial {
            destination.promote().await?;
        }
        checkpoint(transaction).await?;
        Ok(PageCommit::Applied)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;

    #[derive(Default)]
    struct Sink {
        events: Mutex<Vec<String>>,
        lose: Option<&'static str>,
    }
    impl Sink {
        fn record(&self, event: &str) -> Result<(), String> {
            self.events.lock().unwrap().push(event.into());
            if self.lose == Some(event) {
                return Err("lost acknowledgement".into());
            }
            Ok(())
        }
    }
    impl PageDestination for Sink {
        async fn prepare(&self) -> Result<(), String> {
            self.record("prepare")
        }
        async fn replace(&self, key: &str, body: Value, version: i64) -> Result<(), String> {
            assert_eq!(body, serde_json::json!([]));
            self.record(&format!("{key}@{version}"))
        }
        async fn promote(&self) -> Result<(), String> {
            self.record("promote")
        }
    }

    async fn pass(
        sink: &Sink,
        initial: bool,
        current: bool,
        limit: u64,
    ) -> Result<PageCommit, String> {
        PageBatch {
            keys: vec![("a".into(), false), ("b".into(), true)],
            limit,
            initial,
            version: 7,
        }
        .deliver(
            sink,
            (),
            |tx, _| async move { Ok((tx, serde_json::json!([]))) },
            |tx| async move {
                sink.record("fence")?;
                Ok(current.then_some(tx))
            },
            |()| async move { sink.record("commit") },
        )
        .await
    }

    #[tokio::test]
    async fn complete_pass_precedes_activation_and_progress() {
        let sink = Sink::default();
        assert_eq!(
            pass(&sink, true, true, 2).await.unwrap(),
            PageCommit::Applied
        );
        assert_eq!(
            sink.events.into_inner().unwrap(),
            ["prepare", "a@7", "b@7", "fence", "promote", "commit"]
        );
        let sink = Sink::default();
        assert!(pass(&sink, false, true, 1).await.is_err());
        assert!(sink.events.lock().unwrap().is_empty());
        assert_eq!(
            pass(&sink, false, true, 2).await.unwrap(),
            PageCommit::Applied
        );
        assert_eq!(
            sink.events.into_inner().unwrap(),
            ["b@7", "fence", "commit"]
        );
    }

    #[tokio::test]
    async fn stale_epoch_and_uncertain_delivery_cannot_checkpoint() {
        let sink = Sink::default();
        assert_eq!(
            pass(&sink, true, false, 2).await.unwrap(),
            PageCommit::Conflict
        );
        assert_eq!(
            sink.events.into_inner().unwrap(),
            ["prepare", "a@7", "b@7", "fence"]
        );
        for lose in ["prepare", "a@7", "b@7", "promote"] {
            let sink = Sink {
                lose: Some(lose),
                ..Sink::default()
            };
            assert_eq!(
                pass(&sink, true, true, 2).await.unwrap_err(),
                "lost acknowledgement"
            );
            assert_eq!(sink.events.into_inner().unwrap().last().unwrap(), lose);
        }
    }
}
