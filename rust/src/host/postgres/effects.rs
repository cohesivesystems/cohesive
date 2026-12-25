//! One delivery queue for committed transition events and serial workflow calls.
use super::*;
use crate::{Effect, EffectLease, EffectResult, plan::EffectPolicy};

fn policy(value: Json) -> Result<EffectPolicy> {
    let p: EffectPolicy = serde_json::from_value(value).map_err(|e| e.to_string())?;
    p.validate()?;
    Ok(p)
}

impl PostgresApplication {
    pub(super) fn has_suspensions(&self) -> bool {
        self.app
            .ops
            .iter()
            .any(|op| matches!(&op.action,Action::Workflow(w) if w.suspends()))
    }

    fn decode_effect(
        &self,
        instance: String,
        key: String,
        attempt: i32,
        event: Json,
        serial: bool,
    ) -> Result<EffectLease> {
        if serial {
            EffectLease::serial(
                instance,
                self.app.revision.clone(),
                &key,
                attempt,
                serde_json::from_value(event).map_err(|e| e.to_string())?,
            )
        } else {
            Ok(EffectLease::emitted(
                instance,
                self.app.revision.clone(),
                key,
                attempt,
                serde_json::from_value(event).map_err(|e| e.to_string())?,
            ))
        }
    }

    /// Bind workflow calls and future named emissions to a fixed retry policy before serving traffic.
    /// # Errors
    /// Rejects remote stores, absent events, changed bindings and storage errors.
    pub async fn install_effects(&self, input: &[u8]) -> Result<()> {
        let p: EffectPolicy =
            crate::host::journal::decode_delivery(input)?.ok_or("missing policy")?;
        p.validate()?;
        let bindings = self.app.event_bindings();
        if (bindings == json!([]) && !self.has_suspensions()) || !self.remotes.is_empty() {
            return Err("expected local workflow effects or named events".into());
        }
        self.verify().await?;
        let mut tx = self.pool.begin().await.map_err(database)?;
        sqlx::raw_sql(include_str!("effects.sql"))
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        let rows = sqlx::query(
            "INSERT INTO cohesive.effect_binding AS b(model,contracts,policy)
            VALUES($1,$2,$3) ON CONFLICT(singleton) DO UPDATE SET model=b.model
            WHERE b.model=$1 AND b.contracts=$2 AND b.policy=$3",
        )
        .bind(&self.app.revision)
        .bind(bindings)
        .bind(json!(p))
        .execute(&mut *tx)
        .await
        .map_err(database)?
        .rows_affected();
        if rows != 1 {
            return Err("different effect binding".into());
        }
        tx.commit().await.map_err(database)
    }

    /// Reserve a committed effect for at most 60 seconds. A lost worker consumes an attempt.
    /// # Errors
    /// Rejects invalid leases, invalid stored envelopes and storage failures.
    pub async fn claim_effect(&self, lease_ms: i32) -> Result<Option<EffectLease>> {
        if !(1..=60000).contains(&lease_ms) {
            return Err("invalid lease".into());
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        let row: Option<(String, String, Json, i32, Json,bool)> = sqlx::query_as(
            "SELECT instance,effect,event,attempts,policy,ordinal=0 FROM cohesive.effect_outbox q
             CROSS JOIN cohesive.effect_binding WHERE model=$1 AND NOT done
             AND due_ms IS NULL AND expires_at>statement_timestamp() AND ready_at<=statement_timestamp() ORDER BY ready_at,effect
             LIMIT 1 FOR UPDATE OF q SKIP LOCKED",
        )
        .bind(&self.app.revision)
        .fetch_optional(&mut *tx)
        .await
        .map_err(database)?;
        let Some((instance, key, event, count, p, serial)) = row else {
            return Ok(None);
        };
        let attempt = count.checked_add(1).ok_or("attempt overflow")?;
        let delay = policy(p)?.delay(attempt, None)?;
        let lease = self.decode_effect(instance, key, attempt, event, serial)?;
        sqlx::query(
            "UPDATE cohesive.effect_outbox SET attempts=$2,
            leased_until=least(expires_at,statement_timestamp()+$3::int*interval '1 millisecond'),
            ready_at=statement_timestamp()+($3::int::bigint+$4::int)*interval '1 millisecond'
            WHERE effect=$1",
        )
        .bind(lease.key())
        .bind(attempt)
        .bind(lease_ms)
        .bind(delay)
        .execute(&mut *tx)
        .await
        .map_err(database)?;
        tx.commit().await.map_err(database)?;
        Ok(Some(lease))
    }

    fn check_event(&self, lease: &EffectLease) -> Result<()> {
        if lease.revision() != self.app.revision
            || matches!(lease.effect(), Effect::Compensate { .. })
        {
            return Err("wrong effect lease".into());
        }
        Ok(())
    }

    /// Persist the confirmed result before making the continuation runnable.
    /// # Errors
    /// Rejects expired leases, stale attempts and conflicting or invalid results.
    pub async fn complete_effect(&self, lease: &EffectLease, result: EffectResult) -> Result<()> {
        self.resolve(lease, result, false).await
    }

    async fn resolve(&self, lease: &EffectLease, result: EffectResult, parked: bool) -> Result<()> {
        self.check_event(lease)?;
        if matches!(&result,EffectResult::Accepted(s) if s.len()>4096 || s.contains('\0')) {
            return Err("invalid receipt".into());
        }
        let action = lease.map_result(result)?;
        let changed=sqlx::query(
            "UPDATE cohesive.effect_outbox SET done=true,ready_at=NULL,
            leased_until=NULL,resolution=$3 WHERE effect=$1 AND attempts=$2 AND
            ((done AND (resolution=$3 OR (ordinal>0 AND resolution IS NULL))) OR (NOT done AND expires_at>clock_timestamp() AND
            (CASE WHEN $4 THEN ready_at IS NULL AND (leased_until IS NULL OR leased_until<=clock_timestamp())
             ELSE leased_until>clock_timestamp() END)))",
        )
            .bind(lease.key()).bind(lease.attempt()).bind(json!(action)).bind(parked)
            .execute(&self.pool).await.map_err(database)?;
        if changed.rows_affected() != 1 {
            return Err("stale or conflicting effect completion".into());
        }
        Ok(())
    }

    /// Record a transport failure, returning the delay or None for reconciliation.
    /// # Errors
    /// Rejects changed reports, invalid codes, stale leases and storage errors.
    pub async fn fail_effect(&self, lease: &EffectLease, code: &str) -> Result<Option<i32>> {
        self.check_event(lease)?;
        if code.is_empty() || code.len() > 128 || code.contains('\0') {
            return Err("invalid failure code".into());
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        let (p, prior): (Json, Option<String>) = sqlx::query_as(
            "SELECT policy, failures->>$2
            FROM cohesive.effect_outbox q CROSS JOIN cohesive.effect_binding
            WHERE effect=$1 AND model=$3 FOR UPDATE OF q",
        )
        .bind(lease.key())
        .bind(lease.attempt().to_string())
        .bind(&self.app.revision)
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?;
        let delay = policy(p)?.delay(lease.attempt(), Some(code))?;
        if let Some(old) = prior {
            if old != code {
                return Err("conflicting failure".into());
            }
            return Ok(delay);
        }
        let changed = sqlx::query(
            "UPDATE cohesive.effect_outbox SET leased_until=NULL,
            failures=failures||jsonb_build_object($2::int::text,$3::text),
            ready_at=statement_timestamp()+$4::int*interval '1 millisecond'
            WHERE effect=$1 AND attempts=$2 AND NOT done AND leased_until>statement_timestamp()",
        )
        .bind(lease.key())
        .bind(lease.attempt())
        .bind(code)
        .bind(delay)
        .execute(&mut *tx)
        .await
        .map_err(database)?;
        if changed.rows_affected() != 1 {
            return Err("stale effect lease".into());
        }
        tx.commit().await.map_err(database)?;
        Ok(delay)
    }

    /// Discover deliveries requiring operator attention, including lost final leases.
    /// # Errors
    /// Rejects invalid page sizes and storage errors.
    pub async fn parked_keys(&self, after: &str, limit: i32) -> Result<Vec<String>> {
        if !(1..=1000).contains(&limit) {
            return Err("invalid page size".into());
        }
        sqlx::query_scalar(
            "SELECT effect FROM cohesive.effect_outbox CROSS JOIN cohesive.effect_binding
            WHERE model=$1 AND effect>$2 AND NOT done AND due_ms IS NULL AND (ready_at IS NULL OR expires_at<=statement_timestamp())
            AND (leased_until IS NULL OR leased_until<=statement_timestamp())
            ORDER BY effect LIMIT $3",
        )
        .bind(&self.app.revision)
        .bind(after)
        .bind(limit)
        .fetch_all(&self.pool)
        .await
        .map_err(database)
    }

    /// Inspect a parked effect by receiver key, without retrying it.
    /// # Errors
    /// Returns an error for missing, active or malformed publications.
    pub async fn parked_effect(&self, key: &str) -> Result<EffectLease> {
        let (instance,attempt,event,serial):(String,i32,Json,bool)=sqlx::query_as(
            "SELECT instance,attempts,event,ordinal=0 FROM cohesive.effect_outbox CROSS JOIN cohesive.effect_binding
             WHERE model=$1 AND effect=$2 AND NOT done AND due_ms IS NULL AND (ready_at IS NULL OR expires_at<=statement_timestamp())
             AND (leased_until IS NULL OR leased_until<=statement_timestamp())")
             .bind(&self.app.revision).bind(key).fetch_one(&self.pool).await.map_err(database)?;
        self.decode_effect(instance, key.into(), attempt, event, serial)
    }

    /// Confirm a parked publication after verifying receiver success.
    /// # Errors
    /// Rejects active, expired or stale leases and storage failures.
    pub async fn reconcile_effect(&self, lease: &EffectLease) -> Result<()> {
        self.resolve(lease, EffectResult::Published, true).await
    }

    /// Record independent evidence for a parked request before its deadline.
    /// # Errors
    /// Rejects active, expired, conflicting or invalid results.
    pub async fn reconcile_result(&self, lease: &EffectLease, result: EffectResult) -> Result<()> {
        self.resolve(lease, result, true).await
    }
}

#[cfg(test)]
#[test]
fn generates_named_handlers_from_declared_events() {
    let artifact = crate::host::storage::tests::artifact();
    let rust = crate::effect_types(artifact.as_bytes(), "rust").unwrap();
    assert!(rust.contains("emit_fulfillment_stock_reserved"));
    assert!(rust.contains("pub field_quantity: i64"));
    let ts = crate::effect_types(artifact.as_bytes(), "typescript").unwrap();
    assert!(ts.contains(r#""fulfillment/stock-depleted""#));
    assert!(ts.contains(r#"readonly "quantity": bigint"#));
}

#[cfg(test)]
#[tokio::test]
#[ignore = "requires an isolated PostgreSQL database"]
async fn live_schedule_transition_effects() {
    use crate::host::storage::tests::{artifact, stock};
    let app = PostgresApplication::prepare(
        artifact().as_bytes(),
        &std::env::var("SCHEDULE_DATABASE_URL").unwrap(),
    )
    .unwrap();
    app.initialize(stock()).await.unwrap();
    let p = br#"{"maxAttempts":2,"initialDelayMs":1,"maxDelayMs":5,"retryable":["timeout"]}"#;
    app.install_effects(p).await.unwrap();
    app.install_effects(p).await.unwrap();
    let changed = br#"{"maxAttempts":3,"initialDelayMs":1,"maxDelayMs":5,"retryable":["timeout"]}"#;
    assert!(app.install_effects(changed).await.is_err());
    let drain = || app.command_once("drain", "take", "sku", json!({"quantity":5}));
    let decision = drain().await.unwrap().unwrap();
    assert_eq!(drain().await.unwrap().unwrap(), decision);
    app.command_once("empty", "take", "sku", json!({"quantity":1}))
        .await
        .unwrap();
    // A rolled-back receipt must leave no publications behind.
    let mut tx = app.pool.begin().await.unwrap();
    sqlx::query(
        "INSERT INTO cohesive.receipts
        SELECT 'rollback',step,root,key,operation,payload,decision
        FROM cohesive.receipts WHERE instance='drain'",
    )
    .execute(&mut *tx)
    .await
    .unwrap();
    let count: i64 =
        sqlx::query_scalar("SELECT count(*) FROM cohesive.effect_outbox WHERE instance='rollback'")
            .fetch_one(&mut *tx)
            .await
            .unwrap();
    assert_eq!(count, 2);
    tx.rollback().await.unwrap();
    let claim = || app.claim_effect(30000);
    let a = claim().await.unwrap().unwrap();
    let b = claim().await.unwrap().unwrap();
    assert_ne!(a.key(), b.key());
    for lease in [&a, &b] {
        let Effect::EmitEvent {
            contract: (name, 1),
            payload,
        } = lease.effect()
        else {
            panic!()
        };
        assert_eq!(payload["sku"], "sku");
        assert!(
            decision["emissions"]
                .as_array()
                .unwrap()
                .iter()
                .any(|e| e["type"] == name && e["payload"] == *payload)
        );
    }
    assert!(claim().await.unwrap().is_none());
    assert!(
        app.complete_effect(&b, EffectResult::Refused)
            .await
            .is_err()
    );
    app.complete_effect(&b, EffectResult::Published)
        .await
        .unwrap();
    app.complete_effect(&b, EffectResult::Published)
        .await
        .unwrap();
    // The sender pool locks search_path to pg_catalog. Use a separate receiver.
    let receiver = PgPool::connect(&std::env::var("SCHEDULE_DATABASE_URL").unwrap())
        .await
        .unwrap();
    EffectLease::install_receiver(&receiver).await.unwrap();
    a.receive_once(&receiver, async |_| Ok(EffectResult::Published))
        .await
        .unwrap();
    assert_eq!(app.fail_effect(&a, "timeout").await.unwrap(), Some(1));
    assert!(app.fail_effect(&a, "other").await.is_err());
    tokio::time::sleep(std::time::Duration::from_millis(5)).await;
    let retry = claim().await.unwrap().unwrap();
    assert_eq!(a.key(), retry.key());
    let replay = retry
        .receive_once(&receiver, async |_| panic!("duplicate publication"))
        .await
        .unwrap();
    assert_eq!(replay, EffectResult::Published);
    assert!(
        app.complete_effect(&a, EffectResult::Published)
            .await
            .is_err()
    );
    assert_eq!(app.fail_effect(&a, "timeout").await.unwrap(), Some(1));
    assert!(app.parked_effect(a.key()).await.is_err());
    assert_eq!(app.fail_effect(&retry, "timeout").await.unwrap(), None);
    assert_eq!(app.parked_keys("", 10).await.unwrap(), vec![a.key()]);
    let parked = app.parked_effect(a.key()).await.unwrap();
    app.reconcile_effect(&parked).await.unwrap();
    assert!(claim().await.unwrap().is_none());
}
