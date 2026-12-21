//! Schedule instances and linked applications use separate journals on a
//! trusted local filesystem. Cooperating writers
//! hold a stable sibling lock across read, validation, replay and replacement.
//! An adapter receives pending work only after the journal is synchronized.
use crate::{
    Schedule,
    plan::{
        Artifact,
        journal::{ScheduleDelivery, ScheduleJournal, ScheduleStatus},
        package_raw,
        strict::Exact,
        valid_id,
    },
};
use serde::{Serialize, de::DeserializeOwned};
use serde_json::Value as Json;
use std::{
    fs::{self, File},
    io::Write,
    path::{Path, PathBuf},
};

// Deliveries allow ordinary JSON formatting. Reject duplicate properties
// before an open input map can silently retain only the last occurrence.
pub(super) fn decode_delivery<T: DeserializeOwned>(input: &[u8]) -> Result<Option<T>, String> {
    let Exact(value) = serde_json::from_slice(input).map_err(|e| e.to_string())?;
    serde_json::from_value(value).map_err(|e| e.to_string())
}

// A stored model must have exactly the encoding the typed writer produces.
// Compare as it serializes to avoid allocating another journal-sized buffer.
struct Expected<'a>(&'a [u8]);

impl Write for Expected<'_> {
    fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
        self.0 = self.0.strip_prefix(bytes).ok_or_else(|| {
            std::io::Error::new(
                std::io::ErrorKind::InvalidData,
                "noncanonical journal record",
            )
        })?;
        Ok(bytes.len())
    }

    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

pub(super) fn seal(value: &impl Serialize) -> Result<String, String> {
    let body = serde_json::value::to_raw_value(value).map_err(|e| e.to_string())?;
    package_raw(&body)
}

pub(super) fn restore<T: DeserializeOwned + Serialize>(bytes: &[u8]) -> Result<T, String> {
    let model = Artifact::verified_model(bytes)?;
    let value: T = serde_json::from_str(model).map_err(|e| format!("journal: {e}"))?;
    let mut expected = Expected(model.as_bytes());
    serde_json::to_writer(&mut expected, &value).map_err(|e| e.to_string())?;
    if !expected.0.is_empty() {
        return Err("noncanonical journal record".into());
    }
    Ok(value)
}

impl Schedule {
    /// Replay an instance or atomically accept one JSON delivery. Pass JSON
    /// null to inspect existing work. Use the returned revision for every
    /// subsequent delivery. Exact duplicates return the current pending work.
    /// Use a private, pre-existing directory on a local Unix filesystem.
    ///
    /// # Errors
    /// Rejects unsupported filesystems, invalid inputs, stale revisions,
    /// concurrent writers, corrupt history and failed writes. If durability
    /// is uncertain, retry the identical delivery ID and payload.
    #[cfg(unix)]
    pub fn resume(&self, dir: &Path, instance: &str, input: &[u8]) -> Result<Json, String> {
        if !valid_id(instance) || instance.len() > 128 {
            return Err("invalid instance ID".into());
        }
        if self.managed() {
            return Err("external activity policies require PostgreSQL schedule execution".into());
        }
        let delivery = decode_delivery::<ScheduleDelivery>(input)?;
        let storage = Storage::lock(dir, instance)?;
        let (journal, status, changed) = self.advance(instance, storage.read()?, delivery)?;
        if changed {
            storage.replace(&journal)?;
        }
        storage.sync()?;
        serde_json::to_value(status).map_err(|e| e.to_string())
    }

    pub(super) fn advance(
        &self,
        instance: &str,
        current: Option<ScheduleJournal>,
        delivery: Option<ScheduleDelivery>,
    ) -> Result<(ScheduleJournal, ScheduleStatus, bool), String> {
        let mut journal = match current {
            Some(j) => {
                if j.revision != self.revision || j.instance != instance || j.history.is_empty() {
                    return Err("journal instance or revision mismatch".into());
                }
                j
            }
            None => ScheduleJournal {
                revision: self.revision.clone(),
                instance: instance.into(),
                history: vec![],
            },
        };
        let mut changed = false;
        if let Some(ScheduleDelivery { revision, record }) = delivery {
            match journal.history.iter().position(|r| r.id == record.id) {
                Some(i) if journal.history[i] != record => {
                    return Err("conflicting observation ID".into());
                }
                index => {
                    let first = journal.history.is_empty() || index == Some(0);
                    if (!first || revision.is_some()) && revision.as_ref() != Some(&self.revision) {
                        return Err("expected pinned schedule revision".into());
                    }
                    if index.is_none() {
                        journal.history.push(record);
                        changed = true;
                    }
                }
            }
        }
        let result = self.replay(instance, &journal.history)?;
        Ok((journal, result, changed))
    }
}

// All local journal profiles use a stable lock inode, never the file
// being replaced. The guard spans replay, publication and directory sync.
pub(super) struct Storage<'a> {
    dir: &'a Path,
    name: &'a str,
    path: PathBuf,
    _lock: File,
}

impl<'a> Storage<'a> {
    pub(super) fn lock(dir: &'a Path, name: &'a str) -> Result<Self, String> {
        let lock = File::options()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .open(dir.join(format!("{name}.lock")))
            .map_err(|e| e.to_string())?;
        lock.try_lock().map_err(|e| format!("instance lock: {e}"))?;
        Ok(Self {
            dir,
            name,
            path: dir.join(format!("{name}.journal")),
            _lock: lock,
        })
    }

    pub(super) fn read<T: DeserializeOwned + Serialize>(&self) -> Result<Option<T>, String> {
        match fs::read(&self.path) {
            Ok(bytes) => restore(&bytes).map(Some),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(None),
            Err(e) => Err(e.to_string()),
        }
    }

    pub(super) fn replace(&self, value: &impl Serialize) -> Result<(), String> {
        let dir = self.dir;
        let name = self.name;
        let envelope = seal(value)?;
        let (tmp, mut file) = (0..)
            .find_map(|n| {
                let tmp = dir.join(format!(".{name}.{}.{n}.tmp", std::process::id()));
                match File::create_new(&tmp) {
                    Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => None,
                    r => Some(r.map(|file| (tmp, file))),
                }
            })
            .expect("unbounded temporary names")
            .map_err(|e| e.to_string())?;
        file.write_all(envelope.as_bytes())
            .and_then(|_| file.sync_all())
            .and_then(|_| fs::rename(&tmp, &self.path))
            .map_err(|e| e.to_string())?;

        Ok(())
    }

    // Also sync on retries after an ambiguous rename or sync failure.
    pub(super) fn sync(&self) -> Result<(), String> {
        File::open(self.dir)
            .and_then(|d| d.sync_all())
            .map_err(|e| e.to_string())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::plan::journal::Delivery;

    #[test]
    fn duplicate_domain_properties_are_rejected_on_delivery_and_recovery() {
        let offered = br#"{"start":{"method":"pack","body":{"sku":"X","\u0073ku":"Y"}}}"#;
        let error = decode_delivery::<Delivery>(offered).unwrap_err();
        assert!(error.contains("duplicate property"), "{error}");
        let stored = r#"{"revision":"r","instance":"x","history":[{"id":"i","action":{"start":{"sku":"Y"}}}]}"#;
        let bytes = crate::package(stored).unwrap();
        let decoded: ScheduleJournal = restore(bytes.as_bytes()).unwrap();
        assert_eq!(serde_json::to_string(&decoded).unwrap(), stored);
        // Reseal both edits. The typed writer would silently discard the
        // first value or the extra whitespace if we accepted these bytes.
        for changed in [
            stored.replace(r#""sku":"Y""#, r#""sku":"X","\u0073ku":"Y""#),
            stored.replacen('{', "{ ", 1),
        ] {
            let bytes = crate::package(&changed).unwrap();
            let error = restore::<ScheduleJournal>(bytes.as_bytes()).unwrap_err();
            assert!(error.contains("noncanonical journal"), "{error}");
        }
    }
}
