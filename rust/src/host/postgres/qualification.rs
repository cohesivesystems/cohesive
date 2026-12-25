//! Bind one Lean profile to the same database, partition and session settings
//! used by the command adapter. No provider assertions come from the artifact.
use super::{Application, Binding, Json, PostgresApplication, Result, Settings, database, infra};
use infra::{Check, Decision, Rule};
use serde::Serialize;

pub(super) fn bind(app: Application) -> Result<(Application, Vec<Rule>)> {
    let profile: Vec<Rule> =
        serde_json::from_str(infra::RULES).map_err(|_| "invalid generated PostgreSQL profile")?;
    let capabilities: Vec<_> = profile.iter().map(|r| r.requirement).collect();
    let app = app.bind_storage(&capabilities)?;
    super::http::check(&app)?;
    let mut rules = Vec::new();
    for need in app.storage_demands()? {
        let mut candidates = profile.iter().filter(|r| r.requirement == need);
        let rule = candidates.next().ok_or("missing PostgreSQL construction")?;
        if candidates.next().is_some() || rule.checks.is_empty() {
            return Err("ambiguous or empty PostgreSQL construction".into());
        }
        rules.push(rule.clone());
    }
    Ok((app, rules))
}

/// Point-in-time evidence for one deployment. Serialize for inspection only.
/// No saved report can authorize startup or replace a fresh database probe.
#[derive(Serialize)]
pub struct StorageQualification {
    profile: &'static str,
    model: String,
    partition: String,
    decisions: Vec<Decision>,
    #[serde(skip_serializing_if = "Option::is_none")]
    deployment: Option<Binding>,
    settings: Settings,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    secondary: Vec<Json>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    indexes: Vec<super::indexes::Observation>,
    drift: Vec<infra::Gap>,
}

impl StorageQualification {
    /// Accept only when every selected rule has all its observations.
    /// # Errors
    /// A missing premise blocks startup. The full report retains all gaps.
    pub fn verify(&self) -> Result<()> {
        let mut gaps = Vec::new();
        let mut mismatched = false;
        for decision in &self.decisions {
            if !decision.missing.is_empty() {
                mismatched |= decision.missing.contains(&Check::DeploymentPin);
                gaps.push(serde_json::json!({
                    "requirement": decision.rule.requirement, "missing": decision.missing
                }));
            }
        }
        if !self.drift.is_empty() {
            gaps.push(serde_json::json!({"deployment": self.drift}));
        }
        for index in self.indexes.iter().filter(|i| !i.valid) {
            gaps.push(serde_json::json!({"indexMismatch": index}));
        }
        if gaps.is_empty() {
            return Ok(());
        }
        let reason = if mismatched {
            "database deployment mismatch"
        } else if self.indexes.iter().any(|i| !i.valid) {
            "database secondary index mismatch"
        } else {
            "database cannot provide required receipt and subject guarantees"
        };
        Err(format!("{reason}: {}", Json::Array(gaps)))
    }
}

// Match the exact ordered, immediate primary keys used as conflict arbiters.
// LEFT JOIN keeps a missing or replaced table visible as failed evidence.
const TABLES: &str = "
    WITH required(name, keys) AS (VALUES
        ('entities', ARRAY['root','route','key']), ('receipts', ARRAY['instance','step']),
        ('invocations', ARRAY['instance']), ('direct_routes', ARRAY['instance']),
        ('command_intents', ARRAY['instance','step']), ('deployment', ARRAY[]::text[]),
        ('keyed_state', ARRAY['slot']), ('keyed_inputs', ARRAY['slot','key']),
        ('cohesive_sync_publications', ARRAY['name']))
    SELECT r.name, c.oid IS NOT NULL AND (cardinality(r.keys) = 0 OR EXISTS (
        SELECT FROM pg_catalog.pg_index i
        WHERE i.indrelid = c.oid AND i.indisprimary AND i.indisvalid AND i.indimmediate
            AND r.keys = ARRAY(
                SELECT a.attname::text FROM unnest(i.indkey) WITH ORDINALITY AS k(num,pos)
                JOIN pg_catalog.pg_attribute a ON a.attrelid=c.oid AND a.attnum=k.num
                ORDER BY k.pos))),
        coalesce(c.relpersistence = 'p', false)
    FROM required r LEFT JOIN pg_catalog.pg_class c
        ON c.relname = r.name AND c.relkind = 'r' AND c.relnamespace = to_regnamespace(
            CASE WHEN r.name = 'cohesive_sync_publications' THEN 'public' ELSE 'cohesive' END)";

impl PostgresApplication {
    /// Check live storage requirements on one snapshot before accepting traffic.
    /// # Errors
    /// Fails on inaccessible evidence, deployment mismatch or any unsatisfied rule.
    pub async fn verify(&self) -> Result<()> {
        self.inspect_infra().await?.verify()
    }

    /// Inspect this deployment without seeding, writing data or starting workers.
    /// The adapter assumes stable pool settings and exclusive schema management
    /// after startup. This does not establish exclusive execution or failover safety.
    /// # Errors
    /// Database errors abort qualification. Failed checks are returned as evidence.
    pub async fn inspect_infra(&self) -> Result<StorageQualification> {
        let mut tx = self.pool.begin().await.map_err(database)?;
        sqlx::query("SET TRANSACTION ISOLATION LEVEL REPEATABLE READ")
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        let mut report = self.inspect_transaction(&mut tx).await?;
        tx.commit().await.map_err(database)?;
        self.inspect_projections(&mut report.secondary).await?;
        for remote in self.remotes.values() {
            let rows = remote.snapshot().await?;
            report.secondary.push(
                serde_json::json!({"subject":remote.root,"resource":remote.connection,
                "observedRows":rows.len(),"rule":remote.rule,"consistency":"independent"}),
            );
        }
        Ok(report)
    }

    // Installed-store imports check the same local evidence inside the
    // transaction that will publish the document. They exclude remote stores.
    pub(super) async fn inspect_transaction(
        &self,
        tx: &mut sqlx::Transaction<'_, sqlx::Postgres>,
    ) -> Result<StorageQualification> {
        // A new host must not start serving the old alias if its precise
        // inputs are missing or too narrow for a scaled whole value.
        if let Some(tables) = self
            .deployment
            .as_ref()
            .and_then(|b| b.infrastructure.read_tables.as_ref())
        {
            for table in tables {
                let mut columns = Vec::new();
                if let Some(scale) = &table.scaled {
                    columns.push((scale.field.clone(), "int4", true));
                    columns.push((scale.precise.clone(), "int8", false));
                }
                if let Some(field) = &table.writable {
                    columns.extend(table.keys.iter().map(|k| (k.clone(), "text", true)));
                    if table.scaled.as_ref().is_none_or(|s| &s.field != field) {
                        columns.push((field.clone(), "int8", true));
                    }
                }
                if !columns.is_empty() {
                    verify_columns(tx, "public", &table.table, table.keys.clone(), columns).await?;
                }
            }
        }
        if let Some(binding) = &self.deployment {
            for lookup in &binding.lookups {
                lookup.verify(tx).await?;
            }
        }
        self.verify_backfill(tx).await?;
        self.verify_streams(tx).await?;
        self.verify_capture(tx).await?;
        self.verify_publication(tx).await?;
        let settings = Settings::read(tx).await?;
        let mut drift = self
            .deployment
            .as_ref()
            .map_or_else(Vec::new, |binding| settings.gaps(binding));
        let tables: Vec<(String, bool, bool)> = sqlx::query_as(TABLES)
            .fetch_all(&mut **tx)
            .await
            .map_err(database)?;
        let keyed = |name: &str| {
            tables
                .iter()
                .any(|(table, valid, _)| table == name && *valid)
        };
        let logged = |name: &str| {
            tables
                .iter()
                .any(|(table, _, logged)| table == name && *logged)
        };
        if self.cutover.iter().any(|p| p.scope.is_some())
            && ["keyed_state", "keyed_inputs"]
                .iter()
                .any(|table| !keyed(table) || !logged(table))
        {
            return Err("invalid keyed state or input storage".into());
        }
        // The participant's confirmed prefix must survive every crash that
        // its command receipts and workflow admissions survive.
        if self
            .deployment
            .as_ref()
            .is_some_and(|b| b.participant.is_some())
            && !(keyed("cohesive_sync_publications") && logged("cohesive_sync_publications"))
        {
            return Err("participant.mailboxStorageMismatch".into());
        }
        let pinned = if keyed("deployment") {
            let pin: Vec<Json> = sqlx::query_scalar("SELECT pin FROM cohesive.deployment LIMIT 2")
                .fetch_all(&mut **tx)
                .await
                .map_err(database)?;
            let mut expected = self.pin();
            if self.split_recovery() {
                let [installed] = pin.as_slice() else {
                    return Err("missing mixed deployment pin".into());
                };
                let installation = installed["installation"]
                    .as_str()
                    .filter(|s| !s.is_empty())
                    .ok_or("missing mixed installation")?;
                expected["installation"] = serde_json::json!(installation);
                if installed != &expected {
                    return Err("database deployment mismatch".into());
                }
                for remote in self.remotes.values() {
                    remote.bind(installed)?;
                }
            }
            pin == [expected]
        } else {
            false
        };
        if self.automatic_recovery() && !super::recovery::installed(tx).await? {
            drift.push(infra::Gap::RecoveryStorageMismatch);
        }
        // Mixed deployments split invocation identity between workflow
        // admissions and direct command routes. Both must survive replay.
        let invocations = |probe: &dyn Fn(&str) -> bool| {
            probe("invocations")
                && (self.remotes.is_empty() || probe("direct_routes"))
                && (!self.split_recovery() || probe("command_intents"))
        };
        let observed = |check: &Check| match check {
            Check::DeploymentPin => pinned,
            Check::Writable => settings.writable,
            Check::EntityKey => keyed("entities"),
            Check::ReceiptKey => keyed("receipts"),
            Check::InvocationKey => invocations(&keyed),
            Check::LoggedDeployment => logged("deployment"),
            Check::LoggedEntities => logged("entities"),
            Check::LoggedReceipts => logged("receipts"),
            Check::LoggedInvocations => invocations(&logged),
            Check::Fsync => settings.fsync,
            Check::TransactionLocks => settings.transaction_locks,
            Check::SynchronousCommit => settings.synchronous_commit == "on",
        };
        let decisions = self
            .rules
            .iter()
            .map(|rule| Decision {
                missing: rule
                    .checks
                    .iter()
                    .copied()
                    .filter(|c| !observed(c))
                    .collect(),
                rule: rule.clone(),
            })
            .collect();
        Ok(StorageQualification {
            indexes: self.inspect_indexes(tx).await?,
            secondary: Vec::new(),
            profile: infra::PROFILE,
            model: self.app.revision.clone(),
            partition: self.app.partition.clone(),
            decisions,
            deployment: self.deployment.clone(),
            settings,
            drift,
        })
    }
}

// Both projected rows and staged imports require logged storage with
// immediate primary keys, checked against the live catalog.
pub(super) async fn verify_table(
    tx: &mut sqlx::Transaction<'_, sqlx::Postgres>,
    schema: &str,
    name: &str,
    keys: Vec<String>,
    columns: Vec<(String, &str)>,
) -> Result<()> {
    let columns = columns
        .into_iter()
        .map(|(n, k)| {
            let required = !(schema == "cohesive" && n == "cursor");
            (n, k, required)
        })
        .collect();
    verify_columns(tx, schema, name, keys, columns).await
}

/// Verify an immediate primary key and the required nullability of each
/// column. Nullable image columns allow insert and delete observations.
pub(super) async fn verify_columns(
    tx: &mut sqlx::Transaction<'_, sqlx::Postgres>,
    schema: &str,
    name: &str,
    keys: Vec<String>,
    columns: Vec<(String, &str, bool)>,
) -> Result<()> {
    let actual: Vec<(String, String, bool)> = sqlx::query_as(
        "SELECT a.attname::text, t.typname::text, a.attnotnull
                 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                 JOIN pg_attribute a ON a.attrelid=c.oid AND a.attnum>0 AND NOT a.attisdropped
                 JOIN pg_type t ON t.oid=a.atttypid AND t.typnamespace='pg_catalog'::regnamespace
                 WHERE n.nspname=$1 AND c.relname=$2 AND c.relkind='r' AND c.relpersistence='p'
                 AND EXISTS (SELECT FROM pg_index i WHERE i.indrelid=c.oid AND i.indisprimary
                    AND i.indimmediate AND i.indisvalid AND $3::text[]=ARRAY(
                       SELECT k.attname::text FROM unnest(i.indkey) WITH ORDINALITY AS x(num,pos)
                       JOIN pg_attribute k ON k.attrelid=c.oid AND k.attnum=x.num ORDER BY x.pos))",
    )
    .bind(schema)
    .bind(name)
    .bind(keys)
    .fetch_all(&mut **tx)
    .await
    .map_err(database)?;
    for (column, kind, nonnull) in columns {
        if !actual
            .iter()
            .any(|(n, k, required)| n == &column && k == kind && (*required || !nonnull))
        {
            return Err(format!(
                "writer requires logged {schema}.{name} with declared primary key and {column} ({kind})"
            ));
        }
    }
    Ok(())
}
