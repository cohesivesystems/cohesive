import Examples.Multiplex

/-!
# Publish the latest configuration to one replica

Each revision has one immutable value. Older revisions may be skipped.
The controller can stop offering its version once the replica has installed
that revision or a newer one. The two authorities have independent state.
-/
namespace ConfigurationSync
open Cohesive Cohesive.Portable Cohesive.Protocol
open scoped Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.TransitionSyntax Cohesive.RelationSyntax

/-- One pending configuration per replica. -/
def Controller := entitySchema "config/controller" 1 {
  id : text, partition : text, version : integer, setting : text, pending : flag
} identifiedBy id partitionedBy partition

/-- Last locally installed revision. -/
def Replica := entitySchema "config/replica" 1 {
  id : text, partition : text, installed : integer, setting : text
} identifiedBy id partitionedBy partition

/-- One immutable setting. -/
abbrev Update := shape { version : integer, setting : text }

/-- The replica always reports its current revision. -/
abbrev Report := shape { installed : integer }

/-- Decisions remain local to the endpoint. -/
def Decision := enum "config/decision" 1 { installed, unchanged, confirmed, stale }

/-- Emit the latest version only while confirmation is outstanding. -/
def offer := relation fun c : Controller.schema.shape => {
  where c.pending
  select { version := c.version, setting := c.setting }
}

/-- Reject delayed or duplicate versions. The unchanged snapshot still
produces a fresh report if the previous reply was lost. -/
def install : Portable.Transition Replica Update Decision :=
  transition "config/install" 1 fun r update => do
    require (update.version <= r.installed) == false else .unchanged
    set installed := update.version
    set setting := update.setting
    return .installed

/-- A delayed report for a superseded version cannot retire pending work. -/
def observe : Portable.Transition Controller Report Decision :=
  transition "config/observe" 1 fun c report => do
    require c.version <= report.installed else .stale
    set pending := false
    return .confirmed

/-- The two packet layouts are inferred from the four declarations. -/
def sync : Endpoints := {
  sender := Controller
  receiver := Replica
  retry := offer
  receive := install
  reply := mapping { installed := source.installed }
  confirm := observe
}

/-- Both directions can lose, duplicate or reorder messages. -/
def wiring : Protocol.Wiring := {
  target := ⟨"config/sync", 1⟩
  data := Multiplex.packets
  feedback := Multiplex.packets
}

/-- Link without claiming a qualified delivery service. -/
def linked := sync.link wiring [.native Multiplex.datagrams]

/-- The replica missed version 2. -/
def initial : sync.State :=
  (row{ id := "a", partition := "west", version := 3, setting := "green", pending := true },
   row{ id := "a", partition := "west", installed := 1, setting := "blue" })

/-- Lose the report after the update was installed successfully. -/
def lost := sync.run initial [.timeout, .deliver 0, .drop 0]

/-- The second install is rejected, and its report completes the exchange. -/
def recovered := sync.feedback.run lost retryRound

end ConfigurationSync
