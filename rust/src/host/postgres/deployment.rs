//! Independent admission of the Lean deployment export. Inspect the application
//! using its original bytes so infrastructure edits do not change its digest.
use super::{Application, PostgresApplication, Result, database, infra, json, qualification};
use crate::plan::{Artifact, strict::Exact};
use infra::{
    DeploymentSpec, Durability, EntityExecution, Gap, Infrastructure, Isolation, ProcessExecution,
};
use serde::Serialize;
use serde_json::value::RawValue;
use sqlx::{Postgres, Transaction};

#[derive(Clone, Serialize)]
pub(super) struct Binding {
    profile: &'static str,
    fingerprint: String,
    pub(super) infrastructure: Infrastructure,
}

impl Binding {
    pub(super) fn commit(&self) -> &'static str {
        match self.infrastructure.storage.durability {
            Durability::Synchronous => "on",
            Durability::Asynchronous => "off",
        }
    }

    fn validate(&self, app: &Application) -> Result<()> {
        let i = &self.infrastructure;
        let mut gaps = Vec::new();
        if i.id.trim_ascii().is_empty() || !(1..1 << 53).contains(&i.revision) {
            gaps.push(Gap::InvalidIdentity);
        }
        if !(1..1 << 53).contains(&i.storage.version) {
            gaps.push(Gap::InvalidVersion);
        }
        if i.storage.isolation != Isolation::ReadCommitted {
            gaps.push(Gap::UnsupportedIsolation);
        }
        match &app.receipts {
            None => gaps.push(Gap::ReceiptsRequired),
            Some(r) if r.durable && i.storage.durability != Durability::Synchronous => {
                gaps.push(Gap::DurabilityConflict)
            }
            Some(_) => {}
        }
        if i.entities != EntityExecution::Optimistic {
            gaps.push(Gap::ExclusiveTurnsUnavailable);
        }
        if i.processes != ProcessExecution::SerialReplay {
            gaps.push(Gap::SchedulerUnavailable);
        }
        if !(1..=infra::ADMISSION_LIMIT).contains(&i.admission.capacity) {
            gaps.push(Gap::InvalidCapacity);
        }
        if !i
            .admission
            .accept_loss
            .as_ref()
            .is_some_and(|a| !a.owner.trim_ascii().is_empty() && !a.reason.trim_ascii().is_empty())
        {
            gaps.push(Gap::AdmissionLossUnaccepted);
        }
        if !gaps.is_empty() {
            return Err(format!("deployment blocked {}", json!(gaps)));
        }
        Ok(())
    }
}

/// A linked deployment, validated without opening a database or resolving a URL.
pub struct PostgresDeployment {
    binding: Binding,
    app: Application,
    rules: Vec<infra::Rule>,
    sources: super::Sources,
    remote: Option<(String, Vec<usize>)>,
}

impl PostgresDeployment {
    /// Check the envelope, policies, linked catalog and supported execution profile.
    /// # Errors
    /// Invalid declarations or unsupported workflows cannot be published or run.
    pub fn load(bytes: &[u8]) -> Result<Self> {
        let (fingerprint, raw) = Artifact::verified_parts(bytes)?;
        let Exact(value) = serde_json::from_str(raw).map_err(|e| format!("deployment: {e}"))?;
        let spec: DeploymentSpec<&RawValue> =
            serde_json::from_str(raw).map_err(|e| format!("deployment: {e}"))?;
        if spec.profile != infra::DEPLOYMENT
            || value["infrastructure"] != json!(spec.infrastructure)
        {
            return Err("unsupported deployment profile or malformed infrastructure".into());
        }
        let binding = Binding {
            profile: infra::DEPLOYMENT,
            fingerprint,
            infrastructure: spec.infrastructure,
        };
        let program = crate::plan::package_raw(spec.program)?;
        let app = Application::load(program.as_bytes())?;
        binding.validate(&app)?;
        let remote = binding
            .infrastructure
            .cosmos
            .as_ref()
            .map(|r| app.remote_reads(r))
            .transpose()?;
        let (app, rules) = qualification::bind(app)?;
        let sources = PostgresApplication::sources(&app)?;
        Ok(Self {
            binding,
            app,
            rules,
            sources,
            remote,
        })
    }

    /// Maximum retained request identities for this deployment's polling host.
    pub fn admission_capacity(&self) -> usize {
        self.binding.infrastructure.admission.capacity as usize
    }

    /// Supply the operator secret at runtime. Initialize offline or verify before serving.
    /// # Errors
    /// Rejects unsupported connection settings.
    pub fn connect(self, url: &str) -> Result<PostgresApplication> {
        if self.remote.is_some() {
            return Err("missing Cosmos connection".into());
        }
        PostgresApplication::connect(url, self.app, self.rules, self.sources, Some(self.binding))
    }

    /// Bind the secondary resource to a local emulator gateway.
    /// # Errors
    /// Rejects undeclared connections, missing resources and unsupported URLs.
    pub fn connect_mixed(
        self,
        url: &str,
        connection: &str,
        port: u16,
    ) -> Result<PostgresApplication> {
        let (root, reads) = self.remote.ok_or("no secondary binding")?;
        let mut app = PostgresApplication::connect(
            url,
            self.app,
            self.rules,
            self.sources,
            Some(self.binding),
        )?;
        let spec = app
            .deployment
            .as_ref()
            .and_then(|d| d.infrastructure.cosmos.as_ref())
            .ok_or("missing placement")?;
        if port == 0 || spec.binding.offer.connection != connection {
            return Err("wrong Cosmos connection".into());
        }
        app.remote = Some(super::cosmos::Remote::new(
            spec,
            root,
            app.pin(),
            app.partition(),
            reads,
            port,
        ));
        Ok(app)
    }
}

/// Session observations are distinct from declared policy. Probe in the same
/// transaction as initialization or catalog inspection, using the session default for serving.
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Settings {
    pub(super) writable: bool,
    pub(super) fsync: bool,
    pub(super) synchronous_commit: String,
    version: i32,
    isolation: String,
}

impl Settings {
    pub(super) async fn read(tx: &mut Transaction<'_, Postgres>) -> Result<Self> {
        let (writable, fsync, synchronous_commit, version, isolation) = sqlx::query_as(
            "SELECT current_setting('transaction_read_only') = 'off',
                    current_setting('fsync') = 'on', current_setting('synchronous_commit'),
                    current_setting('server_version_num')::integer / 10000,
                    current_setting('default_transaction_isolation')",
        )
        .fetch_one(&mut **tx)
        .await
        .map_err(database)?;
        Ok(Self {
            writable,
            fsync,
            synchronous_commit,
            version,
            isolation,
        })
    }

    pub(super) fn gaps(&self, binding: &Binding) -> Vec<Gap> {
        let mut gaps = Vec::new();
        if self.version as u64 != binding.infrastructure.storage.version {
            gaps.push(Gap::ServerVersion);
        }
        if self.isolation != "read committed" {
            gaps.push(Gap::TransactionIsolation);
        }
        if self.synchronous_commit != binding.commit() {
            gaps.push(Gap::CommitMode);
        }
        gaps
    }
}
