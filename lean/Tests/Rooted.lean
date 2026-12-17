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
  lookups := [{ name := "link", via := path% ref, input := links }]
  children := [⟨"items", items, path% fk, path% n⟩]

def filtered := { mappingSpec with revision := 2, lookups := [
    { name := "link", via := path% ref, input := links, whereEq? := some ("wanted", path% value) }] }

def tables := [
  roots.sqlite "ops" "roots" [("ref", "link_id")] (ordinal := some "ordinal"),
  links.sqlite "directory" "links",
  items.sqlite "ops" "children"]

def main (args : List String) : IO Unit := do
  for invalid in [
      { mappingSpec with root := { roots with nullable := [path% id] } },
      { mappingSpec with lookups := [{ name := "link", via := path% id, input := links }] },
      { mappingSpec with children := [⟨"label", items, path% fk, path% n⟩] }] do
    if let .ok _ := invalid.lower then throw (IO.userError "accepted invalid mapping")
  if let .ok _ := filtered.placeSqlite { tables } then
    throw (IO.userError "allowed independent snapshots without consent")
  for bad in [tables.drop 1, tables.reverse ++ tables, [
      roots.sqlite "ops" "roots" [("ref", "ID")] (ordinal := some "ordinal"),
      links.sqlite "ops" "links", items.sqlite "ops" "children"]] do
    if let .ok _ := filtered.placeSqlite { tables := bad, consistency := .independent } then
      throw (IO.userError "accepted invalid table bindings")
  if args == ["sqlite"] then
    filtered.exportSqlite { tables, consistency := .independent }
  else
    mappingSpec.exportModel
