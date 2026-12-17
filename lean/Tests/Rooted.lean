import Cohesive

/-! One optional lookup and a collection keyed within its owner. -/
open Cohesive Cohesive.Portable Cohesive.Rooted
open scoped Cohesive.Entity Cohesive.ExpressionSyntax

def Root := shape { id : text, ref : text }
def Link := shape { id : text, value : text }
def Item := shape { id : text, fk : text, n : integer }

def roots : Input Root where
  name := "roots"
  key := path% id
  nullable := [path% ref]
  columns := projection fun r => { key := r.id }

def links : Input Link where
  name := "links"
  key := path% id
  columns := projection fun r => { label := r.value }

def items : Input Item where
  name := "children"
  key := path% id
  columns := projection fun r => { item := r.id }

def mappingSpec : Rooted.Mapping Root where
  id := "demo/search"
  revision := 1
  source := location%
  root := roots
  lookups := [⟨"link", path% ref, links⟩]
  children := [⟨"items", items, path% fk, path% n⟩]

def main : IO Unit := do
  for invalid in [
      { mappingSpec with root := { roots with nullable := [path% id] } },
      { mappingSpec with lookups := [⟨"link", path% id, links⟩] },
      { mappingSpec with children := [⟨"label", items, path% fk, path% n⟩] }] do
    if let .ok _ := invalid.lower then throw (IO.userError "accepted invalid mapping")
  mappingSpec.exportModel
