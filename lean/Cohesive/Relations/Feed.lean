import Cohesive.Portable.Adapter

/-! # Evidence for one change input

A subscription can strengthen the interpreter's needs. An adapter supplies
one coherent set of facts for its configured operating envelope. Receipt
routing remains a separate, exact protocol check on the logical input.
-/
namespace Cohesive.Portable.Wire.Runtime

/-- Bounded local conformance profile. Each request and each page has this limit. -/
def syncLimit := 100

/-- Independent promises at one input boundary. No promise spans inputs. -/
inductive FeedGuarantee where
  /-- Complete post-images for inserts and updates. -/
  | afterImage
  /-- Complete pre-images for updates and deletions. -/
  | beforeImage
  /-- Resume at a durable checkpoint while history survives, failing on loss. -/
  | checkpointReplay
  /-- Deletions are observable. -/
  | deletes
  /-- Intermediate mutations are preserved, even between two polls. -/
  | everyMutation
  /-- Changes follow one stable source order within this input. -/
  | inputOrder
  /-- New readers can start from the retained baseline and first page. -/
  | retainedStart
  /-- All changes of a source transaction on this input share a page. -/
  | transactionAligned
  deriving BEq, Ord, Lean.ToJson

/-- Application demand on each input. Capacity measures supported page size,
never a request to wait for a full page or split a transaction. -/
structure FeedRequirements where
  /-- Additional guarantees. The interpreter always imposes its own minimum. -/
  guarantees : List FeedGuarantee := []
  /-- Smallest page capacity acceptable on every input. -/
  minPageCapacity : Nat := 1
  /-- Minimum guaranteed replay window in milliseconds. Zero accepts no time bound. -/
  minRetentionMs : Nat := 0
  deriving BEq, Lean.ToJson

/-- Evidence from a single provider configuration, including its limits. -/
structure FeedDelivery where
  /-- Independent facts in declaration order, without duplicates. -/
  guarantees : List FeedGuarantee
  /-- Largest supported delivery in changes, within other documented limits. -/
  maxChanges : Nat
  /-- Advertised minimum replay window in milliseconds. Omission gives no bound. -/
  retentionMs? : Option Nat := none
  deriving BEq, Lean.ToJson

/-- The rooted interpreter checks exact before images and replays a contiguous
change history. Even a latest-state view needs this evidence with this plan. -/
def rootedFeedMinimum : FeedRequirements := {
  guarantees := [.afterImage, .beforeImage, .checkpointReplay, .deletes, .everyMutation, .inputOrder]
}

/-- A caller-owned complete log from a fenced baseline. It has no source
transaction metadata and no guaranteed wall-clock retention period. -/
def retainedDelivery : FeedDelivery := {
  guarantees := [.afterImage, .beforeImage, .checkpointReplay, .deletes, .everyMutation,
    .inputOrder, .retainedStart]
  maxChanges := syncLimit
}

private def canonical (xs : List FeedGuarantee) :=
  xs.mergeSort (fun a b => compare a b != .gt)

/-- Validate the portable bounds and normalize the authored set before pinning. -/
def FeedRequirements.normalize (r : FeedRequirements) : Except String FeedRequirements := do
  if r.minPageCapacity == 0 || r.minPageCapacity > syncLimit then
    throw s!"feed.invalidLimit minPageCapacity expected 1..{syncLimit}"
  if r.minRetentionMs ≥ UInt64.size then throw "feed.invalidLimit minRetentionMs"
  if r.guarantees.eraseDups != r.guarantees then throw "feed.duplicateGuarantee"
  return { r with guarantees := canonical r.guarantees }

/-- The obligations used by this maintenance plan, independent of placement. -/
def FeedRequirements.effective (r : FeedRequirements) : FeedRequirements :=
  { guarantees := canonical (rootedFeedMinimum.guarantees ++ r.guarantees).eraseDups
    minPageCapacity := max rootedFeedMinimum.minPageCapacity r.minPageCapacity
    minRetentionMs := max rootedFeedMinimum.minRetentionMs r.minRetentionMs }

/-- A failed witness, scoped by the caller to the selected feed and input. -/
inductive FeedGap where
  /-- A required observation or recovery guarantee has no witness. -/
  | missing (fact : FeedGuarantee)
  /-- A finite capacity or retention requirement lacks sufficient evidence. -/
  | limit (name : String) (required : Nat) (available : Option Nat)
  /-- Raw authoring demand failed validation before a profile could be checked. -/
  | invalidDemand (reason : String)
  /-- The supplied profile is malformed for this interpreter. -/
  | invalid (field : String)
  deriving BEq, Lean.ToJson

instance : ToString FeedGap where
  toString
    | .missing fact => s!"feed.guaranteeUnavailable {(Lean.toJson fact).compress}"
    | .limit name n none => s!"feed.limitUnavailable {name} required {n}"
    | .limit name n (some m) => s!"feed.limitExceeded {name} required {n}, available {m}"
    | .invalidDemand reason => reason
    | .invalid field => s!"feed.invalidEvidence {field}"

/-- Inspect all missing obligations on one delivery. Never pool claims from
different providers. The reader must honor the advertised upper bound. -/
def FeedRequirements.gaps (r : FeedRequirements) (d : FeedDelivery) : List FeedGap := Id.run do
  if let .error reason := r.normalize then return [.invalidDemand reason]
  if canonical d.guarantees != d.guarantees || d.guarantees.eraseDups != d.guarantees then
    return [.invalid "guarantees"]
  if d.maxChanges == 0 || d.maxChanges > syncLimit then return [.invalid "maxChanges"]
  if d.retentionMs?.any (fun ms => ms == 0 || ms ≥ UInt64.size) then return [.invalid "retentionMs"]
  let demand := r.effective
  let mut gaps := (demand.guarantees.filter (!d.guarantees.contains ·)).map FeedGap.missing
  if d.maxChanges < demand.minPageCapacity then
    gaps := gaps ++ [.limit "pageCapacity" demand.minPageCapacity (some d.maxChanges)]
  if d.retentionMs?.getD 0 < demand.minRetentionMs then
    gaps := gaps ++ [.limit "retentionMs" demand.minRetentionMs d.retentionMs?]
  return gaps

/-- Explain an incompatible placement before acquiring source resources. -/
def FeedRequirements.check (r : FeedRequirements) (d : FeedDelivery) (context : String) :
    Except String Unit := do
  let gaps := r.gaps d
  unless gaps.isEmpty do throw s!"{context}: {String.intercalate ", " (gaps.map toString)}"

end Cohesive.Portable.Wire.Runtime
