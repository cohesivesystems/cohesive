//! The subscriber lock serializes one flow. Source evidence, the target
//! decision (or durable workflow admission) and dequeue share its transaction.
//! A lost commit reply leaves either all three visible or the original pending row.
use super::{
    Admission, Application, Binding, Json, Occurrence, Postgres, PostgresApplication, Result, Step,
    Transaction, concurrency, database, infra, json,
};
use crate::plan::flow::{Flow, Work};
use infra::{Delivery, Freshness, Maintenance, Ordering, Recovery, StreamStore, StreamView};
use infra::{FlowExecution, Settlement};

impl Binding {
    /// One coherent channel variant must serve every subscriber.
    pub(super) fn uses_scan(&self) -> bool {
        self.flows.iter().any(|f| f.computation.is_stateful())
    }

    pub(super) fn uses_windows(&self) -> bool {
        self.flows.iter().any(|f| f.computation.windowed())
    }

    /// Private workflow bindings never require a JSON Lines or HTTP alias.
    pub(super) fn workflow_flow(&self, method: &str) -> Option<&Flow> {
        let id = method.strip_prefix("flow:")?;
        self.destinations.iter().find_map(|(&slot, flow)| {
            (self.stores[slot].view.subscriber() == id && flow.starts_workflow()).then_some(flow)
        })
    }
}

impl FlowExecution {
    /// Validate the generated limits before any timer or SQL limit is constructed.
    fn valid(&self) -> bool {
        (1..=infra::FLOW_BATCH_LIMIT).contains(&self.batch_size)
            && (1..=infra::FLOW_DELAY_LIMIT).contains(&self.idle_ms)
            && (1..=self.max_retry_ms).contains(&self.retry_ms)
            && self.max_retry_ms <= infra::FLOW_DELAY_LIMIT
    }
}

pub(super) fn link(app: &Application, b: &mut Binding) -> Result<()> {
    if b.flows.is_empty() {
        return Ok(());
    }
    // Reconstruct the allowed supply from the actual engine. The artifact
    // cannot give itself a stronger variant by editing its facilities.
    let variant: infra::Variant =
        serde_json::from_str(match (b.uses_journal(), b.uses_scan(), b.uses_windows()) {
            (false, _, true) => infra::WINDOW_COMMANDS,
            (true, _, true) => infra::WINDOW_VARIANT,
            (false, false, false) => infra::RETAINED_COMMANDS,
            (true, false, false) => infra::RETAINED_VARIANT,
            (false, true, false) => infra::SCAN_COMMANDS,
            (true, true, false) => infra::SCAN_VARIANT,
        })
        .map_err(|_| "invalid generated flow profile")?;
    let mut operators = crate::plan::flow::Operators::new();
    for spec in &b.flows {
        let store = StreamStore {
            view: StreamView {
                stream: spec.stream.clone(),
                subscription: Some(spec.target.clone()),
                maintenance: Maintenance::Asynchronous(Freshness::Eventual),
            },
            control: None,
        };
        let id = store.view.subscriber();
        if spec.realization.connection != b.primary.connection
            || spec.realization.variant != variant
        {
            return Err(format!("{id}: flow channel or evidence mismatch"));
        }
        if !spec.execution.valid() {
            return Err(format!("{id}: invalid flow execution policy"));
        }
        // The exact selected profile supplies durable pending work, retry,
        // identity and replay guards. The target decides the atomic cut.
        let compatible = match spec.requires.settlement {
            Settlement::Delivery => true,
            Settlement::CommandOnce => spec.key.is_some(),
            Settlement::AdmissionOnce => spec.key.is_none() && b.uses_journal(),
        };
        if !compatible {
            return Err(format!("{id}: incompatible flow settlement"));
        }
        if !app.receipts.as_ref().is_some_and(|r| r.durable)
            || spec.requires.delivery != Delivery::AtLeastOnce
            || spec.requires.ordering != Ordering::Unordered
            || !matches!(
                spec.requires.recovery,
                Recovery::None | Recovery::UntilSettled
            )
        {
            return Err(format!("{id}: unsupported retained flow requirements"));
        }
        let flow = Flow::link(app, spec, &mut operators).map_err(|e| format!("{id}: {e}"))?;
        if spec.key.is_none() {
            let method = format!("flow:{id}");
            if !b.uses_journal()
                || app.lines.contains_key(&method)
                || app
                    .routes
                    .iter()
                    .any(|r| r.admission().is_some_and(|a| a.key == method))
            {
                return Err(format!(
                    "{id}: missing journal or ambiguous private workflow binding"
                ));
            }
        }
        b.destinations.insert(b.stores.len(), flow);
        b.stores.push(store);
    }
    Flow::check_feedback(app, b.destinations.values())
}

impl PostgresApplication {
    pub(super) async fn deliver_flow(
        &self,
        tx: &mut Transaction<'static, Postgres>,
        slot: usize,
        flow: &Flow,
    ) -> Result<bool> {
        let binding = self.deployment.as_ref().ok_or("missing flow deployment")?;
        let view = &binding.stores[slot].view;
        let subscriber = view.subscriber();
        // Include all unprojected evidence. The deployment pin already fixes
        // application, partition, exact publisher, source and consumer revision.
        let next = sqlx::query_as::<_, (i64, String, Json, Option<Json>, Option<Json>, bool)>(
            "SELECT p.id,p.stream,jsonb_build_object(
               'payload',e.payload,'capturedUs',e.captured_us,
               'instance',e.instance,'step',e.step,'ordinal',e.ordinal),
               r.flow_input,r.flow_result,
               CASE WHEN $2::text IS NULL THEN e.instance IS NULL AND e.step IS NULL AND e.ordinal IS NULL
               ELSE e.ordinal > 0 AND EXISTS (
                 SELECT FROM cohesive.receipts c WHERE c.instance=e.instance AND c.step=e.step
                 AND c.operation=$2 AND c.decision->'emissions'->(e.ordinal::int-1)=e.payload
               ) END
             FROM cohesive.stream_pending p
             JOIN cohesive.stream_events e USING(stream,id)
             LEFT JOIN cohesive.stream_receipts r ON r.subscriber=p.subscriber AND r.id=p.id
             WHERE p.subscriber=$1 ORDER BY p.id LIMIT 1 FOR UPDATE OF p FOR SHARE OF e",
        )
        .bind(subscriber)
        .bind(flow.publisher(&self.app))
        .fetch_optional(&mut **tx)
        .await
        .map_err(database)?;
        let Some((id, source, input, prior, result, valid_origin)) = next else {
            return Ok(false);
        };
        if !valid_origin || source != view.stream.id() {
            return Err("foreign flow source".into());
        }
        if let Some(prior) = prior {
            if prior != input || result.is_none() {
                return Err("conflicting flow replay".into());
            }
        } else {
            // The consumer lock covers first use as well as updates. Fold in
            // actual delivery order, never infer a watermark from sequence IDs.
            let row = flow.read(&view.stream, input["payload"].clone())?;
            let window = flow.window(&row)?;
            let timing = if let Some(w) = window {
                let watermark = self.read_watermark(tx, slot).await?;
                Some((w, watermark))
            } else {
                None
            };
            let late = timing.is_some_and(|(w, ms)| w.closed(ms));
            let cell = if late { None } else { flow.cell(&row, window)? };
            let checkpoint = if let Some(key) = &cell {
                sqlx::query_scalar(
                    "SELECT checkpoint FROM cohesive.flow_cells WHERE subscriber=$1 AND cell=$2 FOR UPDATE"
                ).bind(subscriber).bind(key).fetch_optional(&mut **tx).await.map_err(database)?
            } else {
                None
            };
            let (work, next) = if late {
                (Work::Late, None)
            } else {
                flow.prepare(&self.app, &row, checkpoint, window)?
            };
            if let Some(candidate) = next {
                let saved = sqlx::query(
                    "INSERT INTO cohesive.flow_cells (subscriber,cell,checkpoint) VALUES ($1,$2,$3)
                     ON CONFLICT(subscriber,cell) DO UPDATE SET checkpoint=EXCLUDED.checkpoint",
                )
                .bind(subscriber)
                .bind(&cell)
                .bind(candidate)
                .execute(&mut **tx)
                .await
                .map_err(database)?;
                if saved.rows_affected() != 1 {
                    return Err("flow checkpoint was not recorded".into());
                }
            }
            let intent = json!([subscriber, id]).to_string();
            let outcome = self
                .settle(
                    tx,
                    flow.sink.operation,
                    &format!("flow:{subscriber}"),
                    &intent,
                    work,
                )
                .await?;
            // Keep the time decision after eviction. An exact replay follows
            // the receipt path above, even when its window is closed now.
            let outcome = match timing {
                Some((w, ms)) => json!({"startMs":w.start,"watermarkMs":ms,"result":outcome}),
                None => outcome,
            };
            // Stateless stores retain the original receipt schema.
            let insert = if let Some(cell) = cell {
                sqlx::query("INSERT INTO cohesive.stream_receipts
                    (scan_cell,stream,id,subscriber,flow_input,flow_result) VALUES ($1,$2,$3,$4,$5,$6)")
                    .bind(cell)
            } else {
                sqlx::query(
                    "INSERT INTO cohesive.stream_receipts
                    (stream,id,subscriber,flow_input,flow_result) VALUES ($1,$2,$3,$4,$5)",
                )
            };
            let written = insert
                .bind(&source)
                .bind(id)
                .bind(subscriber)
                .bind(input)
                .bind(outcome)
                .execute(&mut **tx)
                .await
                .map_err(database)?;
            if written.rows_affected() != 1 {
                return Err("flow receipt was not recorded".into());
            }
        }
        let removed =
            sqlx::query("DELETE FROM cohesive.stream_pending WHERE subscriber=$1 AND id=$2")
                .bind(subscriber)
                .bind(id)
                .execute(&mut **tx)
                .await
                .map_err(database)?;
        if removed.rows_affected() != 1 {
            return Err("flow occurrence was not dequeued".into());
        }
        Ok(true)
    }

    // Both delivery paths borrow the caller's transaction. Never invoke an
    // independent command API or start the workflow inline.
    pub(super) async fn settle(
        &self,
        tx: &mut Transaction<'static, Postgres>,
        operation: usize,
        method: &str,
        intent: &str,
        work: Work,
    ) -> Result<Json> {
        Ok(match work {
            Work::Late => json!("late"),
            Work::Filtered => json!("filtered"),
            Work::Invalid(reason) => json!({"invalid":reason}),
            Work::Command(key, cmd) => {
                let op = self
                    .app
                    .operation(Occurrence::flow(intent), operation, &key, &cmd)?;
                if self.app.serialized_root(self.app.ops[operation].root) {
                    concurrency::lock(tx, self.partition(), op.request.root, &key).await?;
                }
                let decision = op
                    .execute(Step::in_scope(self, tx))
                    .await?
                    .ok_or("missing flow command subject")?;
                json!({"command":intent,"applied":decision["applied"],"outcome":decision["outcome"]})
            }
            Work::Start(args) => match self.admit_in(tx, operation, method, intent, args).await? {
                Admission::Accepted(instance) => json!({"workflow":instance}),
                Admission::Conflict => return Err("conflicting flow admission".into()),
                Admission::Full => return Err("flow admission capacity exhausted".into()),
            },
        })
    }
}
