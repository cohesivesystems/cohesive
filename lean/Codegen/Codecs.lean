import Lean
import Cohesive.Portable.Definitions
import Cohesive.Portable.TransitionWire

/-!
# Generate the Rust application codecs

Inspect the actual Lean declarations. Proof arguments have no wire
representation. Numeric widths, transparent layouts and result-only
variants are explicit decisions of this profile. Unknown types fail
generation rather than silently crossing the boundary as opaque JSON.
-/
open Lean Meta
open Cohesive.Portable
open Cohesive.Portable.IR

private def names : List Name :=
  [``Ref, ``DefinitionKind, ``DefinitionRef, ``DefinitionPin,
   ``Wire.Kind, ``Wire.Layout, ``Cohesive.EnumSchema, ``Cohesive.Bounds,
   ``Cohesive.Refinement, ``Wire.Refinements, ``Wire.Entity, ``Wire.Reference,
   ``Wire.Domain, ``Wire.Read, ``Wire.Expr, ``Wire.Outputs, ``Wire.Emission,
   ``Wire.Body, ``Transition.Trigger, ``Wire.Substitution, ``Wire.Test, ``Wire.Rule,
   ``Wire.Validation]

private def rustName (n : Name) : String :=
  if n == ``Ref then "Target"
  else if n == ``Wire.Layout then "Shape"
  else n.getString!

-- A declaration may abstract over its field operand. The same tree binds
-- names to slots in Rust and admits a path type for query expressions.
private partial def rustType (e : Expr) (param : Option Expr := none) : MetaM String := do
  if some e == param then return "F"
  if e.isConstOf ``String then return "String"
  if e.isConstOf ``Nat then return "u64"
  if e.isConstOf ``Int then return "i64"
  -- Value only deserializes the three scalar cases. Row-only variants are skipped.
  if e.isConstOf ``Wire.Literal then return "super::model::Value"
  if e.isAppOfArity ``List 1 then return "Vec<" ++ (← rustType e.appArg! param) ++ ">"
  if e.isAppOfArity ``Prod 2 then
    return "(" ++ (← rustType e.appFn!.appArg! param) ++ ", " ++ (← rustType e.appArg! param) ++ ")"
  if let .const n _ := e.getAppFn then
    if names.contains n then
      match e.getAppArgs with
      | #[] => return rustName n
      | #[arg] => return rustName n ++ "<" ++ (← rustType arg param) ++ ">"
      | _ => pure ()
  throwError "unsupported Rust codec field {e}"

private def derives (n : Name) : String :=
  let extra :=
    if n == ``DefinitionKind then "Clone, Copy, PartialOrd, Ord, "
    else if [``Ref, ``DefinitionRef, ``DefinitionPin].contains n then "Clone, PartialOrd, Ord, "
    else if n == ``Wire.Refinements || n == ``Wire.Validation then "Default, "
    else if n == ``Wire.Kind || n == ``Wire.Layout then "Clone, "
    else ""
  "#[derive(" ++ extra ++ "Debug, PartialEq, Eq, Deserialize, Serialize)]\n"

private def recordFields (env : Environment) (info : InductiveVal) : MetaM (Array String) := do
  let mut lines := #[]
  for field in getStructureFields env info.name do
    let proj ← getConstInfo (info.name ++ field)
    -- Stop after the type parameter and the record. A function-valued
    -- field must reach rustType intact and be rejected.
    let some ty ← forallBoundedTelescope proj.type (some (info.numParams + 1)) (fun xs type => do
      if ← isProp type then return none
      return some (← rustType type (if info.numParams == 0 then none else some xs[0]!))) | continue
    let key := field.getString!
    let ident := if key == "targetRevision" then "target_revision" else key
    if ident != key then lines := lines.push ("#[serde(rename = \"" ++ key ++ "\")]")
    let label := if info.name == ``Wire.Substitution then "" else ident ++ ": "
    lines := lines.push ("pub(in crate::plan) " ++ label ++ ty ++ ",")
  return lines

private def variant (parent ctor : Name) : MetaM String := do
  let c ← getConstInfoCtor ctor
  let args ← forallTelescope c.type fun xs result => do
    let param := if c.numParams == 0 then none else some xs[0]!
    let mut types := #[]
    for arg in xs[c.numParams:] do
      let ty ← inferType arg
      if ← isProp ty then continue
      -- Only a direct recursive edge needs a box. A vector already owns
      -- its children indirectly. Lengths and counts have the same u32 limit.
      let ty ← if ty == result then pure "Box<Self>"
        else if [``Cohesive.Bounds.length, ``Wire.Test.length, ``Wire.Test.count].contains ctor &&
            ty.isConstOf ``Nat then pure "u32"
        else if ← isDefEq ty (mkConst ``Wire.Layout) then pure "Box<Shape>"
        else rustType ty param
      types := types.push ty
    return types
  let tag :=
    if ctor == ``Transition.Trigger.nullValue then Wire.triggerTag .nullValue
    else if ctor == ``Transition.Trigger.missing then Wire.triggerTag .missing
    else ctor.getString!
  let outputOnly := ctor == ``Wire.Kind.object || ctor == ``Wire.Kind.optional
  let attr := if outputOnly then ", skip_deserializing" else ""
  let annotation :=
    if parent == ``Wire.Emission then ""
    else if parent == ``Wire.Test && ctor == ``Cohesive.Bounds.range then "#[serde(skip)]\n"
    else "#[serde(rename = \"" ++ tag ++ "\"" ++ attr ++ ")]\n"
  let payload := if args.isEmpty then "" else "(" ++ String.intercalate ", " args.toList ++ ")"
  return annotation ++ tag.capitalize ++ payload ++ ","

private def declaration (n : Name) : MetaM String := do
  let env ← getEnv
  if n == ``Wire.Layout then
    let .defnInfo d ← getConstInfo n | throwError "expected layout alias"
    return derives n ++ "#[serde(transparent)]\npub(crate) struct " ++ rustName n ++
      "(pub(in crate::plan) " ++ (← rustType d.value) ++ ");\n"
  let info ← getConstInfoInduct n
  if info.numParams > 1 || info.numIndices != 0 then throwError "unsupported codec parameters for {n}"
  if info.numParams == 1 && info.type.bindingDomain! != mkSort Level.one then
    throwError "expected a field type parameter for {n}"
  let name := rustName n ++ (if info.numParams == 0 then "" else "<F>")
  if isStructure env n then
    let fields := String.intercalate "\n" (← recordFields env info).toList
    if n == ``Wire.Substitution then
      return derives n ++ "pub(crate) struct " ++ name ++ "(\n" ++ fields ++ "\n);\n"
    return derives n ++ "#[serde(deny_unknown_fields)]\npub(crate) struct " ++ name ++ " {\n" ++
      fields ++ "\n}\n"
  -- Preserve declaration order for untagged alternatives. Ord on definition
  -- kinds instead follows the stable wire tags.
  let mut ctors := if n == ``Wire.Emission then info.ctors else
    info.ctors.mergeSort (fun a b => a.getString! ≤ b.getString!)
  -- Prepared rules also carry catalog ranges. Reuse that constructor and
  -- exclude it from both directions of the command codec.
  if n == ``Wire.Test then ctors := ctors ++ [``Cohesive.Bounds.range]
  let attr := if n == ``Wire.Emission then "#[serde(untagged)]\n" else ""
  return derives n ++ attr ++ "pub(crate) enum " ++ name ++ " {\n" ++
    String.intercalate "\n" (← ctors.mapM (variant n)) ++ "\n}\n"

elab "rustCodecs%" : term => do
  let declarations ← liftMetaM (names.mapM declaration)
  return toExpr ("// Generated by lean/Codegen/Codecs.lean. Do not edit.\n" ++
    "use serde::{Deserialize, Serialize};\n\n" ++ String.intercalate "\n" declarations)

def main : IO Unit := IO.print rustCodecs%
