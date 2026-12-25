import Examples.ConfigurationSync

/-! A user-authored protocol with no new channel qualification rule. -/
namespace ConfigurationSync
open Cohesive Cohesive.Portable Cohesive.Protocol
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax Cohesive.TransitionSyntax

-- Both directions use the existing flow matcher. The datagrams qualify for
-- scoped packets alone. They cannot guarantee that a report reaches us.
#guard linked.toOption.any fun b =>
  let ds := b.controls.directions
  b.dependencies.length == 1 && ds.map (·.declaration.target.id) == #["config/install", "config/observe"] &&
    ds.all fun f =>
      f.declaration.requires.delivery == .bestEffort &&
      (Multiplex.datagrams.assess #[f]).toOption.any (·.selected?.isSome)

#guard (sync.link { wiring with feedback.variant.revision := 2 } [.native Multiplex.datagrams]).toOption.isNone
#guard (sync.link wiring [.native { Multiplex.datagrams with
  variants := Multiplex.datagrams.variants.map fun v => { v with facilities := [] } }]).toOption.isNone

-- The inspection document includes the actual projection and version.
#guard linked.toOption.any fun b =>
  let alternate : Endpoints := { sync with reply := mapping { installed := 0 } }
  (alternate.link wiring [.native Multiplex.datagrams]).toOption.any fun other =>
    Lean.toJson b.controls.reply != Lean.toJson other.controls.reply &&
      b.controls.receive.revision == install.revision

-- The ordinary command compiler refuses key writes even on a cold path.
private def invalid : Portable.Transition Replica Update Decision :=
  transition "config/invalid" 1 fun r update => do
    if update.version == 99 then {
      set id := update.setting
      return .installed
    } else { return .unchanged }

#guard match ({ sync with receive := invalid } : Endpoints).link wiring [.native Multiplex.datagrams] with
  | .error (.invalidEndpoints _ message) => message.contains "cannot write key field"
  | _ => false

#guard ({ sync with confirm := { observe with id := install.id } } : Endpoints).lower wiring.target
  |>.toOption.isNone
#guard ({ sync with confirm := { observe with revision := 0 } } : Endpoints).lower wiring.target
  |>.toOption.isNone

-- An ordinary experiment cannot advertise the same capabilities as
-- either qualified profile. The command and projection must also agree.
example (_experiment : Protocol.Binding Protocol.Wiring) : True := by
  fail_if_success
    let _ : Channel.Variant := _experiment.variant
  trivial

example : True := by
  fail_if_success
    let _ : Endpoints := { sync with reply := mapping { version := source.installed } }
  trivial

example : lost.sender = initial.1 := rfl
example : lost.receiver = ("a", "west", 3, "green", ()) := rfl
example : lost.wire = [] := rfl
example : recovered.sender = ("a", "west", 3, "green", false, ()) := rfl
example : recovered.receiver = lost.receiver := rfl
example : sync.feedback.retry recovered.sender = none := rfl
example : sync.feedback.confirm initial.1 (2, ()) = initial.1 := rfl
example : sync.feedback.receive recovered.receiver (1, "old", ()) = (recovered.receiver, (3, ())) := rfl
example : sync.run initial ([.timeout, .drop 0] ++ retryRound) = recovered := rfl

end ConfigurationSync
