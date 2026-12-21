//! Durable maintenance over retained logs or independent change feeds.
//! One admitted publication authority owns the subscriber's keyed results and progress.
//! No connection or in-memory progress is required to survive an attempt.
mod feed;
mod native;

use super::{
    postgres::{database, synchronous_connection as connection},
    publication::{
        PublicationAccess, PublicationCatalog, PublicationRecord, PublicationWriter, Publisher,
    },
    storage::Result,
};
use crate::plan::{
    Artifact, Object, fingerprint,
    rooted::{MaintenancePlan, cdc::Feed},
    runtime::{
        FeedRequirements, SourceSettlement, SubscriptionDeployment, SubscriptionSource,
        SubscriptionState, SyncPage,
    },
    strict, valid_id,
};
use serde_json::{Value as Json, json};
use sqlx::PgConnection;
use std::collections::BTreeMap;

enum Sources {
    Retained(String),
    Feeds(Vec<Feed>),
}

fn url<'a>(urls: &'a BTreeMap<String, String>, name: &str) -> Result<&'a str> {
    urls.get(name)
        .map(String::as_str)
        .ok_or_else(|| format!("missing subscription resource {name}"))
}

/// A self-contained subscription, including its checked maintenance graph.
/// Credentials and mutable progress remain outside the deployment artifact.
pub struct SubscriptionWorker {
    plan: MaintenancePlan,
    name: String,
    stream: String,
    settlement: SourceSettlement,
    source: Sources,
    publication: Publisher,
    contract: String,
    pin: String,
}

fn status(state: &SubscriptionState) -> Json {
    json!({"epoch":state.epoch,"through":state.through,"pending":state.pending,"result":state.result})
}

impl SubscriptionWorker {
    /// Admit a Lean deployment before resolving any resources. The stream is
    /// shared by consumers of one graph. Each publication also pins its exact
    /// consumer revision, settlement policy and placement.
    /// # Errors
    /// Rejects changed bytes, invalid names, unsupported providers and incomplete
    /// or incompatible mappings before any database I/O.
    pub fn load(bytes: &[u8]) -> Result<Self> {
        Self::load_with(bytes, &crate::ChangeFeedCatalog::builtins()?)
    }

    /// Resolve every feed against the supplied trusted registrations before I/O.
    /// The prepared subscription owns its readers and borrows no catalog.
    /// # Errors
    /// Rejects unknown versions, forged capabilities, invalid settings and
    /// incompatible mappings in addition to the checks in [Self::load].
    pub fn load_with(bytes: &[u8], catalog: &crate::ChangeFeedCatalog) -> Result<Self> {
        Self::load_with_catalogs(bytes, catalog, &PublicationCatalog::builtins()?)
    }

    /// Resolve exact reader and publication profiles against host registrations.
    /// # Errors
    /// Unsupported evidence, changed profiles and malformed settings fail before I/O.
    pub fn load_with_catalogs(
        bytes: &[u8],
        catalog: &crate::ChangeFeedCatalog,
        publishers: &PublicationCatalog,
    ) -> Result<Self> {
        let (artifact, model) = Artifact::verified_parts(bytes)?;
        let deployment: SubscriptionDeployment =
            strict::request_object(model.as_bytes()).map_err(|e| format!("subscription: {e}"))?;
        let pin = fingerprint(&json!(["subscription/1", artifact]).to_string());
        let SubscriptionDeployment {
            subscription,
            placement,
        } = deployment;
        let publication = publishers.prepare(
            placement.publication,
            &subscription.maintain,
            &subscription.settlement,
        )?;
        let name = subscription.consumer()?.to_owned();
        let requirements = FeedRequirements::effective(subscription.requirements)?;
        let stream = subscription.source;
        for (role, id) in [
            ("name", &name),
            ("source", &stream),
            ("publication resource", &publication.resource),
        ] {
            if !valid_id(id) || id.len() > 128 {
                return Err(format!("invalid subscription {role}"));
            }
        }
        let revision = fingerprint(&json!(subscription.maintain).to_string());
        let plan = MaintenancePlan::prepare(
            subscription.maintain,
            subscription.source_schema,
            revision.clone(),
        )?;
        let (source, contract) = match placement.source {
            SubscriptionSource::Postgres(source) => {
                if !valid_id(&source)
                    || source.len() > 128
                    || matches!(subscription.settlement, SourceSettlement::Selected(_))
                {
                    return Err("invalid retained resource or settlement".into());
                }
                if source == publication.resource && publication.kind != "postgres" {
                    return Err(format!("mixed feed providers for {source}"));
                }
                requirements.check_retained(&source)?;
                let scope = match plan.capture_schema() {
                    Some(schema) => json!(["retained/3", schema, stream, source]),
                    None => json!(["retained/2", revision, stream, source]),
                };
                let contract = fingerprint(&scope.to_string());
                (Sources::Retained(source), contract)
            }
            SubscriptionSource::Feeds(bindings) => {
                let feeds = plan.feeds(
                    bindings,
                    &subscription.settlement,
                    &requirements,
                    (&publication.resource, &publication.kind),
                    catalog,
                )?;
                (
                    Sources::Feeds(feeds),
                    fingerprint(&json!(["feeds/2", pin]).to_string()),
                )
            }
        };
        Ok(Self {
            plan,
            name,
            stream,
            settlement: subscription.settlement,
            source,
            publication,
            contract,
            pin,
        })
    }

    /// Inspect logical stream references by input name without resolving any
    /// connection. Multiple destinations over one input share a single scan.
    pub fn streams(&self) -> Json {
        self.plan.streams(&self.stream)
    }

    /// Source domains and the publication resource. Independent feeds contribute
    /// one domain per feed in ID order, so a shared domain can appear repeatedly.
    pub fn resources(&self) -> (Vec<&str>, &str) {
        let names = match &self.source {
            Sources::Retained(name) => vec![name.as_str()],
            Sources::Feeds(feeds) => feeds.iter().map(|f| f.source.domain.as_str()).collect(),
        };
        (names, &self.publication.resource)
    }

    /// Return the manually populated log resource only when one was declared.
    pub fn retained_source(&self) -> Option<&str> {
        match &self.source {
            Sources::Retained(name) => Some(name),
            Sources::Feeds(_) => None,
        }
    }

    /// Install the provider tables and register the immutable position-zero catalog.
    /// # Errors
    /// A different baseline or revision requires a fresh stream.
    pub async fn retain(&self, source: &str, bytes: &[u8]) -> Result<Json> {
        self.retained_source()
            .ok_or("independent feeds own capture")?;
        let snapshot: Object =
            strict::request_object(bytes).map_err(|e| format!("baseline: {e}"))?;
        self.plan.program().start(&snapshot)?;
        let mut db = connection(source).await?;
        sqlx::raw_sql(feed::INSTALL)
            .execute(&mut db)
            .await
            .map_err(database)?;
        let epoch = self.seed(&mut db, Json::Object(snapshot)).await?;
        Ok(json!({"epoch":epoch}))
    }

    /// Append an immutable, single-input page to a retained catalog incarnation.
    /// # Errors
    /// Rejects gaps, conflicting retries, changed sources and malformed images.
    pub async fn append(&self, source: &str, epoch: &str, bytes: &[u8]) -> Result<Json> {
        self.retained_source()
            .ok_or("independent feeds own capture")?;
        let page: SyncPage = strict::request_object(bytes).map_err(|e| format!("page: {e}"))?;
        let mut db = connection(source).await?;
        let ordinal = self.append_page(&mut db, epoch, page).await?;
        Ok(json!({"epoch":epoch,"ordinal":ordinal}))
    }

    /// Publish the baseline and its starting checkpoint together. Existing
    /// compatible subscriptions keep their current progress, including settlement.
    /// For the first independent feed baseline the operator must fence all writers until
    /// this call commits and supply fresh dedicated PostgreSQL slots.
    /// # Errors
    /// A missing source, changed binding or invalid catalog blocks provisioning.
    pub async fn provision(
        &self,
        sources: &BTreeMap<String, String>,
        publication: &str,
    ) -> Result<Json> {
        let turn = self
            .publication
            .store
            .acquire(publication, &self.name, PublicationAccess::Provision)
            .await?;
        let (epoch, snapshot, cursors) = match &self.source {
            Sources::Retained(name) => {
                // Verify the retained contract even on idempotent provisioning.
                let (epoch, baseline) = self
                    .baseline(&mut connection(url(sources, name)?).await?)
                    .await?;
                if let Some(record) = turn.current {
                    let saved = self.check(record)?;
                    if epoch != saved.epoch {
                        return Err("retained source changed".into());
                    }
                    return Ok(status(&saved));
                }
                let Json::Object(snapshot) = baseline else {
                    return Err("invalid retained baseline".into());
                };
                (epoch, snapshot, None)
            }
            Sources::Feeds(feeds) => {
                if let Some(record) = turn.current {
                    return Ok(status(&self.check(record)?));
                }
                let (snapshot, cursors) = native::baseline(feeds, sources).await?;
                let epoch = fingerprint(&json!([self.contract, cursors]).to_string());
                (epoch, snapshot, Some(cursors))
            }
        };
        let result = self.plan.program().start(&snapshot)?;
        let initial = SubscriptionState {
            snapshot,
            result,
            epoch,
            through: 0,
            pending: None,
            cursors,
        };
        self.save(turn.writer, &initial).await?;
        Ok(status(&initial))
    }

    fn digest(&self, value: &Json) -> String {
        // The tuple uses the same JSON array representation without copying
        // every row into another Value before hashing.
        fingerprint(&serde_json::to_string(&(&self.pin, value)).expect("JSON values serialize"))
    }

    // Compare both binding and contents. A successful read is the only basis
    // for the next commit, including after an ambiguous connection failure.
    fn check(&self, record: PublicationRecord) -> Result<SubscriptionState> {
        let PublicationRecord {
            binding,
            state: value,
            digest,
        } = record;
        if binding != self.pin {
            return Err("missing or incompatible subscription".into());
        }
        if self.digest(&value) != digest {
            return Err("subscription checkpoint changed".into());
        }
        let state: SubscriptionState =
            serde_json::from_value(value).map_err(|_| "invalid subscription state")?;
        if state.result.revision != self.plan.program().revision()
            || state.through > i64::MAX as u64
        {
            return Err("incompatible subscription revision or position".into());
        }
        match (&self.source, &state.cursors) {
            (Sources::Retained(_), None) => {}
            (Sources::Feeds(feeds), Some(cursors))
                if feeds.iter().map(|feed| &feed.id).eq(cursors.keys()) => {}
            _ => return Err("subscription cursor identities changed".into()),
        }
        Ok(state)
    }

    async fn acquire(
        &self,
        publication: &str,
    ) -> Result<(SubscriptionState, Box<dyn PublicationWriter>)> {
        let turn = self
            .publication
            .store
            .acquire(publication, &self.name, PublicationAccess::Advance)
            .await?;
        let current = turn.current.ok_or("missing or incompatible subscription")?;
        Ok((self.check(current)?, turn.writer))
    }

    async fn save(
        &self,
        writer: Box<dyn PublicationWriter>,
        state: &SubscriptionState,
    ) -> Result<()> {
        let state = json!(state);
        writer
            .publish(PublicationRecord {
                binding: self.pin.clone(),
                digest: self.digest(&state),
                state,
            })
            .await
    }

    /// Inspect all extents and their common boundary without contacting the source.
    /// # Errors
    /// Missing, corrupt or incompatible state cannot be reported as current.
    pub async fn status(&self, publication: &str) -> Result<Json> {
        let state = self.check(
            self.publication
                .store
                .inspect(publication, &self.name)
                .await?,
        )?;
        Ok(status(&state))
    }

    // The provider operation commits on a separate connection. If its reply
    // or the following local confirmation is lost, retry the exact receipt.
    async fn settle(
        &self,
        sources: &BTreeMap<String, String>,
        writer: Box<dyn PublicationWriter>,
        mut state: SubscriptionState,
    ) -> Result<Json> {
        if let Some(receipt) = state.pending.take() {
            let input = &state
                .result
                .trace
                .first()
                .ok_or("missing settlement input")?
                .input;
            if !self.settlement.required(input) || receipt != self.digest(&json!(state)) {
                return Err("incompatible settlement identity".into());
            }
            match &self.source {
                Sources::Retained(name) => {
                    self.acknowledge(
                        &mut connection(url(sources, name)?).await?,
                        &state.epoch,
                        state.through as i64,
                        &receipt,
                    )
                    .await?
                }
                Sources::Feeds(feeds) => native::settle(feeds, sources, &state, input).await?,
            }
            self.save(writer, &state).await?;
        }
        Ok(status(&state))
    }

    /// Commit at most one next page. A pending receipt takes the entire
    /// turn. Concurrent callers serialize at the publication authority.
    /// # Errors
    /// Redeliver after failure. Publication may already have committed even
    /// when the source or the final confirmation is unavailable.
    pub async fn poll(
        &self,
        sources: &BTreeMap<String, String>,
        publication: &str,
    ) -> Result<Json> {
        let (mut state, writer) = self.acquire(publication).await?;
        if state.pending.is_some() {
            return self.settle(sources, writer, state).await;
        }
        let (page, moved) = match &self.source {
            Sources::Retained(name) => (
                self.next(
                    &mut connection(url(sources, name)?).await?,
                    &state.epoch,
                    state.through as i64,
                )
                .await?,
                false,
            ),
            Sources::Feeds(feeds) => native::next(feeds, sources, &mut state).await?,
        };
        let Some(page) = page else {
            // Empty batches may still advance a token or idle WAL fence.
            if moved {
                self.save(writer, &state).await?;
            }
            return Ok(status(&state));
        };
        // Reconstruct the dependency index from the durable working set. The
        // next page must never build on a projection inconsistent with that set.
        let mut program = self.plan.program();
        if program.start(&state.snapshot)?.extents != state.result.extents {
            return Err("subscription publication mismatch".into());
        }
        state.result.trace.clear();
        program.advance(&mut state.snapshot, &mut state.result, &page)?;
        state.through += 1;
        if self.settlement.required(&page.changes[0].input) {
            state.pending = Some(self.digest(&json!(state)));
        }
        self.save(writer, &state).await?;
        if state.pending.is_none() {
            return Ok(status(&state));
        }
        // Another worker can settle or advance after our commit. Reacquire
        // and use its current state, never overwrite a newer checkpoint.
        let (latest, writer) = self.acquire(publication).await?;
        self.settle(sources, writer, latest).await
    }
}
