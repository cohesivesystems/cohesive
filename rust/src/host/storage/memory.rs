//! Host-lifetime reference implementation. One short critical section
//! compares the read version and installs both visible results.
use super::*;
use std::{
    collections::BTreeMap,
    sync::{Mutex, MutexGuard},
};

#[derive(Default)]
struct State {
    rows: BTreeMap<(String, String), (i64, Json)>,
    receipts: BTreeMap<(String, i64), Receipt>,
}

/// Direct named transition interpreter with volatile atomic receipts.
/// Only this handle owns its rows and receipts. It provides no crash recovery,
/// admission queue, workflow scheduler or network listener.
pub struct MemoryCommands {
    app: Application,
    state: Mutex<State>,
}

impl MemoryCommands {
    /// Bind an atomic receipt catalog and validate offline rows addressed
    /// by a point-read method and local key. Reject durable requirements.
    /// # Errors
    /// Returns an admission error for unsupported contracts, invalid rows or duplicate keys.
    pub fn prepare(bytes: &[u8], rows: Vec<(&str, String, Json)>) -> Result<Self> {
        let app = Application::for_storage(
            bytes,
            &[Capability::AtomicReceipts, Capability::CreateIfAbsent],
        )?;
        let mut state = State::default();
        for (name, key, body) in rows {
            let (root, body) = app.seed(name, &key, body)?;
            if state.rows.insert((root, key), (1, body)).is_some() {
                return Err("duplicate seed key".into());
            }
        }
        Ok(Self {
            app,
            state: Mutex::new(state),
        })
    }

    fn lock(&self) -> Result<MutexGuard<'_, State>> {
        self.state
            .lock()
            .map_err(|_| "memory repository unavailable".into())
    }

    /// Apply a command or recover its retained decision. None means missing
    /// current state for an update. Keep occurrences unique for this store's lifetime.
    /// # Errors
    /// Returns validation, occurrence identity or subject conflicts without publication.
    pub async fn command_once(
        &self,
        instance: &str,
        method: &str,
        key: &str,
        args: Json,
    ) -> Result<Option<Json>> {
        let (i, cmd) = self.app.direct(method, args)?;
        self.app
            .operation(Occurrence::direct(instance), i, key, &cmd)?
            .execute(self)
            .await
    }
}

impl Store for &MemoryCommands {
    async fn lookup(&mut self, id: Occurrence<'_>) -> Result<Option<Receipt>> {
        Ok(self
            .lock()?
            .receipts
            .get(&(id.instance.into(), id.step))
            .cloned())
    }

    async fn read(&mut self, req: &Request<'_>) -> Result<Option<(i64, Json)>> {
        Ok(self
            .lock()?
            .rows
            .get(&(req.root.into(), req.key.into()))
            .cloned())
    }

    async fn publish(&mut self, req: &Request<'_>, change: &Candidate) -> Result<bool> {
        let mut state = self.lock()?;
        let address = (req.root.into(), req.key.into());
        let slot = (req.occurrence.instance.into(), req.occurrence.step);
        if state.receipts.contains_key(&slot)
            || state.rows.get(&address).map(|r| r.0) != change.version
        {
            return Ok(false);
        }
        if let Some(body) = change.write() {
            let next = change
                .version
                .unwrap_or(0)
                .checked_add(1)
                .ok_or("version exhausted")?;
            state.rows.insert(address, (next, body.clone()));
        }
        state.receipts.insert(
            slot,
            Receipt {
                root: req.root.into(),
                key: req.key.into(),
                operation: req.operation.into(),
                payload: req.payload.clone(),
                decision: change.decision.clone(),
            },
        );
        Ok(true)
    }
}
