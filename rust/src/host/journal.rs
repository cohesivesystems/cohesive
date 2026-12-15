//! One file per instance on a trusted local filesystem. Cooperating writers
//! hold a stable sibling lock across read, validation, replay and replacement.
//! An adapter receives pending work only after the journal is synchronized.
use crate::{
    Schedule, package,
    plan::{Artifact, schedule::Record, valid_id},
};
use serde::{Deserialize, Serialize};
use serde_json::Value as Json;
use std::{
    fs::{self, File},
    io::Write,
    path::Path,
};

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Journal {
    revision: String,
    instance: String,
    history: Vec<Record>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Delivery {
    revision: Option<String>,
    record: Record,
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
        let delivery: Option<Delivery> =
            serde_json::from_slice(input).map_err(|e| e.to_string())?;
        let path = dir.join(format!("{instance}.journal"));
        let lock = File::options()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .open(dir.join(format!("{instance}.lock")))
            .map_err(|e| e.to_string())?;
        lock.try_lock().map_err(|e| format!("instance lock: {e}"))?;
        let mut journal = match fs::read(&path) {
            Ok(bytes) => {
                let envelope = Artifact::decode(&bytes)?;
                let j: Journal =
                    serde_json::from_str(envelope.model.get()).map_err(|e| e.to_string())?;
                if j.revision != self.revision || j.instance != instance || j.history.is_empty() {
                    return Err("journal instance or revision mismatch".into());
                }
                j
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Journal {
                revision: self.revision.clone(),
                instance: instance.into(),
                history: vec![],
            },
            Err(e) => return Err(e.to_string()),
        };
        let mut changed = false;
        if let Some(Delivery { revision, record }) = delivery {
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
        if changed {
            let body = serde_json::to_string(&journal).map_err(|e| e.to_string())?;
            let (tmp, mut file) = (0..)
                .find_map(|n| {
                    let tmp = dir.join(format!(".{instance}.{}.{n}.tmp", std::process::id()));
                    match File::create_new(&tmp) {
                        Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => None,
                        r => Some(r.map(|file| (tmp, file))),
                    }
                })
                .expect("unbounded temporary names")
                .map_err(|e| e.to_string())?;
            file.write_all(package(&body).as_bytes())
                .and_then(|_| file.sync_all())
                .and_then(|_| fs::rename(&tmp, &path))
                .map_err(|e| e.to_string())?;
        }
        // Retry a directory sync even after an ambiguous prior result.
        File::open(dir)
            .and_then(|d| d.sync_all())
            .map_err(|e| e.to_string())?;
        Ok(result)
    }
}
