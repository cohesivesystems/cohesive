//! One bounded computation under a realized channel's publication fence.
//! The adapter owns admission, state validation, resource locks and I/O.
//! Only the driver can consume the writer or release a committed result.
use super::storage::Result;

/// A writer and its observed state are acquired together. Dropping the
/// writer without committing must discard tentative effects. A local
/// transaction has unit state and keeps its working set in the writer.
pub(super) trait Channel {
    type State;
    type Writer;
    async fn acquire(&self) -> Result<(Self::State, Self::Writer)>;
    async fn commit(&self, writer: Self::Writer, state: &Self::State) -> Result<()>;

    /// Only a channel with a persisted receipt implements this pair.
    fn pending(&self, _state: &Self::State) -> bool {
        false
    }
    async fn acknowledge(&self, _state: &mut Self::State) -> Result<()> {
        Err("channel cannot acknowledge a persisted receipt".into())
    }
}

/// A bounded computation receives a borrow, never the right to publish.
/// Its output can be a scheduling hint, a ticket, or unit for cursor progress.
pub(super) trait Computation<C: Channel> {
    type Output;
    async fn compute(
        &self,
        state: &mut C::State,
        writer: &mut C::Writer,
    ) -> Result<Option<Self::Output>>;
}

/// Execute once. None means no change. Some includes progress without a
/// business effect, such as a moved cursor or a filtered occurrence.
/// Any error stops the turn. A retry must acquire fresh durable state.
pub(super) async fn execute<C: Channel, M: Computation<C>>(
    channel: &C,
    computation: &M,
) -> Result<(C::State, Option<M::Output>)> {
    let (mut state, mut writer) = channel.acquire().await?;
    let mut result = None;
    if !channel.pending(&state) {
        result = computation.compute(&mut state, &mut writer).await?;
        if result.is_none() {
            if channel.pending(&state) {
                return Err("idle computation produced a receipt".into());
            }
            return Ok((state, None));
        }
        channel.commit(writer, &state).await?;
        if !channel.pending(&state) {
            return Ok((state, result));
        }
        // A competing owner may have confirmed this receipt or even advanced.
        // Reload under a fresh fence. Never compute twice or reuse a stale writer.
        (state, writer) = channel.acquire().await?;
    }
    if channel.pending(&state) {
        channel.acknowledge(&mut state).await?;
        if channel.pending(&state) {
            return Err("channel did not confirm receipt".into());
        }
        channel.commit(writer, &state).await?;
    }
    Ok((state, result))
}

/// A replayable replacement can use a source-owned ticket instead of a
/// persisted receiver receipt. Loss after commit leaves the source dirty.
/// The caller must provide idempotent replacement and exact ticket matching.
pub(super) async fn replace<C: Channel, M: Computation<C>>(
    channel: &C,
    computation: &M,
    settle: impl AsyncFnOnce(M::Output) -> Result<()>,
) -> Result<bool> {
    let (_, Some(ticket)) = execute(channel, computation).await? else {
        return Ok(false);
    };
    settle(ticket).await?;
    Ok(true)
}

#[cfg(test)]
mod tests;
