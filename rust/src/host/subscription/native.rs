//! One bounded turn across independent feeds. Commit the provider cursor and the
//! logical page together. A reader never uses the local counter as a resume token.
#[cfg(feature = "mongodb")]
mod mongo;
mod pg;

use super::{BTreeMap, Feed, Json, Object, Result, SubscriptionState, SyncPage, url};
use crate::plan::{
    rooted::cdc::MAX_ROWS,
    runtime::{ChangeFeedCursor, RootedChange},
};

type Resources = BTreeMap<String, String>;
type Cursors = BTreeMap<String, ChangeFeedCursor>;

pub(super) async fn baseline(feeds: &[Feed], urls: &Resources) -> Result<(Object, Cursors)> {
    let mut snapshot = Object::new();
    let mut cursors = Cursors::new();
    for f in feeds {
        let resource = url(urls, &f.source.domain)?;
        let (rows, cursor) = f.reader.baseline(&f.source, resource).await?;
        if cursor.scope.is_empty() || cursor.token.is_empty() {
            return Err(format!("missing initial cursor for {}", f.id));
        }
        cursors.insert(f.id.clone(), cursor);
        snapshot.insert(f.source.input.clone(), Json::Array(rows));
    }
    Ok((snapshot, cursors))
}

pub(super) async fn next(
    feeds: &[Feed],
    urls: &Resources,
    state: &mut SubscriptionState,
) -> Result<(Option<SyncPage>, bool)> {
    let cursors = state.cursors.as_mut().ok_or("missing feed cursors")?;
    let mut moved = false;
    // Start after the last delivered input, including when idle feeds were skipped.
    let start = state
        .result
        .trace
        .first()
        .and_then(|s| feeds.iter().position(|f| f.source.input == s.input))
        .map_or(0, |i| i + 1);
    for f in feeds.iter().cycle().skip(start).take(feeds.len()) {
        let resource = url(urls, &f.source.domain)?;
        let cursor = cursors.get_mut(&f.id).ok_or("missing feed cursor")?;
        let (changes, token) = f.reader.next(&f.source, resource, cursor).await?;
        if changes.len() as u64 > f.max_changes {
            return Err(format!(
                "feed {} exceeded advertised maxChanges {}",
                f.id, f.max_changes
            ));
        }
        if token.is_empty() || changes.iter().any(|c| c.input != f.source.input) {
            return Err(format!("invalid delivery for feed {}", f.id));
        }
        if cursor.token != token {
            cursor.token = token;
            moved = true;
        } else if !changes.is_empty() {
            return Err("change feed did not advance".into());
        }
        if !changes.is_empty() {
            let position = state
                .result
                .checkpoints
                .get(&f.source.input)
                .copied()
                .unwrap_or_default()
                .checked_add(1)
                .ok_or("input position exhausted")?;
            return Ok((Some(SyncPage { position, changes }), true));
        }
    }
    Ok((None, moved))
}

pub(super) async fn settle(
    feeds: &[Feed],
    urls: &Resources,
    state: &SubscriptionState,
    input: &str,
) -> Result<()> {
    let feed = feeds
        .iter()
        .find(|f| f.source.input == input)
        .ok_or("unknown feed settlement input")?;
    let cursor = state
        .cursors
        .as_ref()
        .and_then(|c| c.get(&feed.id))
        .ok_or("missing settlement position")?;
    feed.reader
        .settle(&feed.source, url(urls, &feed.source.domain)?, cursor)
        .await
}
