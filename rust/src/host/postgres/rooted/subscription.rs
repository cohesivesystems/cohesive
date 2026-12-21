//! Durable maintenance over retained logs or independent change feeds.
//! One PostgreSQL authority owns the subscriber's keyed results and progress.
//! No connection or in-memory progress is required to survive an attempt.
mod feed;
mod native;

use super::{Json, PgConnection, Result, connect, database};
use crate::plan::{
    Artifact, Object, fingerprint,
    rooted::{MaintenancePlan, cdc::Feed},
    runtime::{
        FeedRequirements, SourceSettlement, SubscriptionDeployment, SubscriptionSource,
        SubscriptionState, SubscriptionStore, SyncPage,
    },
    strict, valid_id,
};
use serde_json::json;
use sqlx::{Connection, Postgres, Transaction};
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

const INSTALL: &str = r#"
CREATE TABLE IF NOT EXISTS public.cohesive_sync_publications(
    name text COLLATE "C" PRIMARY KEY,
    binding text NOT NULL,
    state jsonb NOT NULL,
    digest text NOT NULL
);"#;

enum Access {
    Inspect,
    Update,
}

/// A self-contained subscription, including its checked maintenance graph.
/// Credentials and mutable progress remain outside the deployment artifact.
pub struct PostgresSubscription {
    plan: MaintenancePlan,
    name: String,
    stream: String,
    settlement: SourceSettlement,
    source: Sources,
    publication: String,
    contract: String,
    pin: String,
}

// Confirmed writes must survive a server restart under PostgreSQL's normal
// durable-storage assumptions, including when a caller defaults to async commit.
async fn connection(url: &str) -> Result<PgConnection> {
    let mut db = connect(url).await?;
    sqlx::query("SET synchronous_commit = on")
        .execute(&mut db)
        .await
        .map_err(database)?;
    Ok(db)
}

fn status(state: &SubscriptionState) -> Json {
    json!({"epoch":state.epoch,"through":state.through,"pending":state.pending,"result":state.result})
}

impl PostgresSubscription {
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
        let (artifact, model) = Artifact::verified_parts(bytes)?;
        let deployment: SubscriptionDeployment =
            strict::request_object(model.as_bytes()).map_err(|e| format!("subscription: {e}"))?;
        let pin = fingerprint(&json!(["subscription/1", artifact]).to_string());
        let SubscriptionDeployment {
            subscription,
            placement,
        } = deployment;
        let SubscriptionStore::Postgres(publication) = placement.publication;
        let name = subscription.consumer()?.to_owned();
        let requirements = FeedRequirements::effective(subscription.requirements)?;
        let stream = subscription.source;
        for (role, id) in [
            ("name", &name),
            ("source", &stream),
            ("publication resource", &publication),
        ] {
            if !valid_id(id) || id.len() > 128 {
                return Err(format!("invalid subscription {role}"));
            }
        }
        let revision = fingerprint(&json!(subscription.maintain).to_string());
        let plan = MaintenancePlan::prepare(subscription.maintain, revision.clone())?;
        let (source, contract) = match placement.source {
            SubscriptionSource::Postgres(source) => {
                if !valid_id(&source)
                    || source.len() > 128
                    || matches!(subscription.settlement, SourceSettlement::Selected(_))
                {
                    return Err("invalid retained resource or settlement".into());
                }
                requirements.check_retained(&source)?;
                let contract =
                    fingerprint(&json!(["retained/2", revision, stream, source]).to_string());
                (Sources::Retained(source), contract)
            }
            SubscriptionSource::Feeds(bindings) => {
                let feeds = plan.feeds(
                    bindings,
                    &subscription.settlement,
                    &requirements,
                    &publication,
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

    /// Source domains and the publication resource. Independent feeds contribute
    /// one domain per feed in ID order, so a shared domain can appear repeatedly.
    pub fn resources(&self) -> (Vec<&str>, &str) {
        let names = match &self.source {
            Sources::Retained(name) => vec![name.as_str()],
            Sources::Feeds(feeds) => feeds.iter().map(|f| f.source.domain.as_str()).collect(),
        };
        (names, &self.publication)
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
        let mut db = connection(publication).await?;
        sqlx::raw_sql(INSTALL)
            .execute(&mut db)
            .await
            .map_err(database)?;
        let mut tx = db.begin().await.map_err(database)?;
        let (epoch, snapshot, cursors) = match &self.source {
            Sources::Retained(name) => {
                let (epoch, baseline) = self
                    .baseline(&mut connection(url(sources, name)?).await?)
                    .await?;
                let Json::Object(snapshot) = baseline else {
                    return Err("invalid retained baseline".into());
                };
                (epoch, snapshot, None)
            }
            Sources::Feeds(feeds) => {
                // Serialize first use even before a publication row exists.
                sqlx::query("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))")
                    .bind(&self.name)
                    .execute(&mut *tx)
                    .await
                    .map_err(database)?;
                let exists: bool = sqlx::query_scalar(
                    "SELECT EXISTS(SELECT FROM public.cohesive_sync_publications WHERE name=$1)",
                )
                .bind(&self.name)
                .fetch_one(&mut *tx)
                .await
                .map_err(database)?;
                if exists {
                    let (state, _) = self.read(&mut tx, Access::Update).await?;
                    tx.commit().await.map_err(database)?;
                    return Ok(status(&state));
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
        let value = json!(initial);
        sqlx::query(
            "INSERT INTO public.cohesive_sync_publications(name,binding,state,digest)
             VALUES($1,$2,$3,$4) ON CONFLICT(name) DO NOTHING",
        )
        .bind(&self.name)
        .bind(&self.pin)
        .bind(&value)
        .bind(self.digest(&value))
        .execute(&mut *tx)
        .await
        .map_err(database)?;
        let (saved, _) = self.read(&mut tx, Access::Update).await?;
        if initial.epoch != saved.epoch {
            return Err("retained source changed".into());
        }
        tx.commit().await.map_err(database)?;
        Ok(status(&saved))
    }

    fn digest(&self, value: &Json) -> String {
        // The tuple uses the same JSON array representation without copying
        // every row into another Value before hashing.
        fingerprint(&serde_json::to_string(&(&self.pin, value)).expect("JSON values serialize"))
    }

    // Compare both binding and contents. A successful read is the only basis
    // for the next commit, including after an ambiguous connection failure.
    async fn read(
        &self,
        db: &mut PgConnection,
        access: Access,
    ) -> Result<(SubscriptionState, String)> {
        let query = match access {
            Access::Inspect => {
                "SELECT state,digest FROM public.cohesive_sync_publications
                                WHERE name=$1 AND binding=$2"
            }
            Access::Update => {
                "SELECT state,digest FROM public.cohesive_sync_publications
                               WHERE name=$1 AND binding=$2 FOR UPDATE"
            }
        };
        let (value, digest): (Json, String) = sqlx::query_as(query)
            .bind(&self.name)
            .bind(&self.pin)
            .fetch_optional(db)
            .await
            .map_err(database)?
            .ok_or("missing or incompatible subscription")?;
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
        Ok((state, digest))
    }

    async fn save(
        &self,
        mut tx: Transaction<'_, Postgres>,
        prior: &str,
        state: &SubscriptionState,
    ) -> Result<()> {
        let value = json!(state);
        let saved: Option<bool> = sqlx::query_scalar(
            "UPDATE public.cohesive_sync_publications SET state=$4,digest=$5
             WHERE name=$1 AND binding=$2 AND digest=$3
             RETURNING state=$4 AND digest=$5 AND binding=$2 AND name=$1",
        )
        .bind(&self.name)
        .bind(&self.pin)
        .bind(prior)
        .bind(&value)
        .bind(self.digest(&value))
        .fetch_optional(&mut *tx)
        .await
        .map_err(database)?;
        if saved != Some(true) {
            return Err("subscription checkpoint was not persisted".into());
        }
        tx.commit().await.map_err(database)
    }

    /// Inspect all extents and their common boundary without contacting the source.
    /// # Errors
    /// Missing, corrupt or incompatible state cannot be reported as current.
    pub async fn status(&self, publication: &str) -> Result<Json> {
        let (state, _) = self
            .read(&mut connect(publication).await?, Access::Inspect)
            .await?;
        Ok(status(&state))
    }

    // The provider operation commits on a separate connection. If its reply
    // or the following local confirmation is lost, retry the exact receipt.
    async fn settle(
        &self,
        sources: &BTreeMap<String, String>,
        tx: Transaction<'_, Postgres>,
        mut state: SubscriptionState,
        prior: &str,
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
            self.save(tx, prior, &state).await?;
        } else {
            tx.commit().await.map_err(database)?;
        }
        Ok(status(&state))
    }

    /// Commit at most one next page. A pending receipt takes the entire
    /// turn. Concurrent callers serialize at the publication row.
    /// # Errors
    /// Redeliver after failure. Publication may already have committed even
    /// when the source or the final confirmation is unavailable.
    pub async fn poll(
        &self,
        sources: &BTreeMap<String, String>,
        publication: &str,
    ) -> Result<Json> {
        let mut db = connection(publication).await?;
        let mut tx = db.begin().await.map_err(database)?;
        let (mut state, prior) = self.read(&mut tx, Access::Update).await?;
        if state.pending.is_some() {
            return self.settle(sources, tx, state, &prior).await;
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
                self.save(tx, &prior, &state).await?;
            } else {
                tx.commit().await.map_err(database)?;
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
        self.save(tx, &prior, &state).await?;
        if state.pending.is_none() {
            return Ok(status(&state));
        }
        // Another worker can settle or advance after our commit. Reacquire
        // and use its current state, never overwrite a newer checkpoint.
        let mut tx = db.begin().await.map_err(database)?;
        let (latest, digest) = self.read(&mut tx, Access::Update).await?;
        self.settle(sources, tx, latest, &digest).await
    }
}
