import Cohesive.Portable.Requirements

/-!
# Receipt storage realization

The application supplies semantic requirements. A deployment selects one construction
for the whole partition. This profile is interpreted by the PostgreSQL adapter at
startup and can also be evaluated against hypothetical observations in Lean.
-/
namespace Cohesive.Infra
open Portable.IR

/-- The selected adapter and revision of the construction, independent of the application. -/
def postgresProfile := "postgres-receipts/2"

/-- Positive observations required from the selected deployment. Absence fails closed. -/
inductive Check where
  /-- Exactly one pin matches the application digest, partition and storage layout. -/
  | deploymentPin
  /-- Every subject has an immediate primary key on root, physical components and local identity. -/
  | entityKey
  /-- Every receipt has an immediate primary key on instance and step. -/
  | receiptKey
  /-- Every invocation has an immediate primary key on instance. -/
  | invocationKey
  /-- The adapter session can start read-write transactions. -/
  | writable
  /-- Deployment metadata uses permanent storage. -/
  | loggedDeployment
  /-- Entity rows use permanent storage. -/
  | loggedEntities
  /-- Step outcomes use permanent storage. -/
  | loggedReceipts
  /-- Workflow inputs and outcomes use permanent storage. -/
  | loggedInvocations
  /-- PostgreSQL reports fsync enabled. -/
  | fsync
  /-- The adapter session uses its declared synchronous_commit setting. -/
  | synchronousCommit
  /-- The serving role can take the transaction lock used by keyed commands. -/
  | transactionLocks
  deriving BEq, Lean.ToJson

/-- A single sufficient construction for one requirement in this profile.
The adapter protocol and environmental assumptions remain visible even on success. -/
structure Rule where
  /-- The semantic requirement from the linked application. -/
  requirement : Capability
  /-- All of these observations must hold together. -/
  checks : List Check
  /-- Protocol implemented by this adapter and exercised by conformance tests. -/
  adapter : List String
  /-- Operating conditions outside the reach of startup probes. -/
  assumptions : List String
  deriving Lean.ToJson

private def atomic : Rule where
  requirement := .«atomic-receipts»
  checks := [.deploymentPin, .writable, .entityKey, .receiptKey, .invocationKey]
  adapter := ["Validate the observed subject version and publish the decision and receipt in one transaction.",
              "Match retries by occurrence and compare the original intent."]
  assumptions := ["All writers use this protocol on one authoritative database with a stable dedicated schema.",
                  "Retain invocation records and receipts throughout the retry horizon."]

/-- Durable publication extends every premise of atomic publication.
Conditional creation shares its subject fence with the receipt construction. -/
def postgres : List Rule := [
  atomic,
  { atomic with
    requirement := .«durable-receipts»
    checks := atomic.checks ++ [.loggedDeployment, .loggedEntities, .loggedReceipts,
      .loggedInvocations, .fsync, .synchronousCommit]
    assumptions := atomic.assumptions ++ ["The storage stack honors PostgreSQL WAL flushes across restart."] },
  { requirement := .«create-if-absent»
    checks := [.entityKey]
    adapter := ["Insert on the subject key and roll back on conflict."]
    assumptions := [] },
  { requirement := .«serialized-commands»
    checks := [.deploymentPin, .writable, .transactionLocks]
    adapter := ["Lock the root, partition and key before reading the receipt or subject.",
                "Evaluate and publish on the same transaction, including absent subjects and rejections."]
    assumptions := ["Every writer uses the same key protocol on one authoritative PostgreSQL database.",
                    "Session loss aborts the transaction. Detached calculations cannot publish through another session."] }]

/-- A decision names both the full construction and every failed observation, in rule order. -/
structure Decision where
  /-- Selected construction, including any residual assumptions. -/
  rule : Rule
  /-- Empty means the observed deployment qualifies under those assumptions. -/
  missing : List Check
  deriving Lean.ToJson

/-- Reference interpretation. Unsupported requirements have no construction.
Pass only storage demands here. Interpreter features are checked separately. -/
def assess (observed : Check → Bool) (need : Capability) : Option Decision := do
  let [rule] := postgres.filter (·.requirement == need) | none
  guard (!rule.checks.isEmpty)
  return ⟨rule, rule.checks.filter fun check => !observed check⟩

end Cohesive.Infra
