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
  children := [⟨"items", items, path% fk, some (path% n), []⟩]

def filtered := { mappingSpec with revision := 2, lookups := [
    { name := "link", via := path% ref, input := links, whereEq? := some ("wanted", path% value) }] }

def tables := [
  roots.sqlite "ops" "roots" [("ref", "link_id")] (ordinal := some "ordinal"),
  links.sqlite "directory" "links",
  items.sqlite "ops" "children"]

def Edit := shape { id : text, ref : text, rank : integer, active : flag }

def change : Rooted.Update Edit where
  id := "demo/change"
  revision := 1
  source := location%
  edit := {
    name := "roots"
    key := path% id
    nullable := [path% ref]
    columns := projection fun row => { note := row.ref rank := row.rank active := row.active } }

def main (args : List String) : IO Unit := do
  let direct := { mappingSpec with lookups := [] }
  let sources := [roots.postgres "ops" "roots", items.postgres "ops" "items" [("fk", "parent")]]
  for bad in [mappingSpec.backfill sources 2 4, direct.backfill sources 0 4,
      direct.backfill sources 2 (2^31-1), direct.backfill (sources.drop 1) 2 4,
      direct.backfill [roots.postgres "ops" "roots", items.postgres "other" "items"] 2 4,
      direct.backfill [roots.postgres "ops" "roots", items.postgres "ops" "items" [("fk","id")]] 2 4] do
    if let .ok _ := bad then throw (IO.userError "accepted invalid backfill")
  if args == ["backfill"] then return ← direct.exportBackfill sources 2 4
  if args == ["batch"] then
    let extras := { items with name := "extras" }
    let both := { direct with
      children := direct.children.concat ⟨"extras", extras, path% fk, some (path% n), []⟩ }
    return ← both.exportBackfill (sources ++
      [extras.postgres "ops" "extras" [("fk", "parent")]]) 2 4
  for aliases in [[("note", "ID")], [("ref", "invalid")], [("id", ""), ("note", "text")]] do
    if let .ok _ := change.placeSqlite "ops" "roots" aliases then
      throw (IO.userError "accepted invalid update alias")
  let bad := { change with edit := { change.edit with columns := projection fun row => { id := row.ref } } }
  if let .ok _ := bad.placeSqlite "ops" "roots" then
    throw (IO.userError "accepted mutable identity")
  if args == ["update"] then
    return ← change.exportSqlite "ops" "roots" [("note", "the note")]
  for invalid in [
      { mappingSpec with root := { roots with nullable := [path% id] } },
      { mappingSpec with lookups := [{ name := "link", via := path% id, input := links }] },
      { mappingSpec with children := [⟨"label", items, path% fk, some (path% n), []⟩] }] do
    if let .ok _ := invalid.lower then throw (IO.userError "accepted invalid mapping")
  if let .ok _ := filtered.placeSqlite { tables } then
    throw (IO.userError "allowed independent snapshots without consent")
  for bad in [tables.drop 1, tables.reverse ++ tables, [
      roots.sqlite "ops" "roots" [("ref", "ID")] (ordinal := some "ordinal"),
      links.sqlite "ops" "links", items.sqlite "ops" "children"]] do
    if let .ok _ := filtered.placeSqlite { tables := bad, consistency := .independent } then
      throw (IO.userError "accepted invalid table bindings")
  let page : Rooted.HttpPage := {
    path := "/results", offset := "skip", pageSize := "take", defaultSize := 1, maxSize := 2,
    invalidQuery := ⟨400, "bad-query"⟩, invalidPageSize? := some ⟨400, "bad-count"⟩,
    missingRelation := ⟨422, "missing"⟩ }
  let deployment : SqlitePlacement := { tables, consistency := .independent }
  for bad in [{ page with offset := "WANTED" }, { page with maxSize := 0 },
      { page with path := "/../items" }, { page with invalidQuery := ⟨200, "oops"⟩ }] do
    if let .ok _ := filtered.placeSqlite deployment (some bad) then
      throw (IO.userError "accepted invalid page")
  let cursor := { page with
    offset := "offset"
    position? := some (.cursor "after")
    invalidCursor? := some ⟨400, "bad-cursor"⟩ }
  for bad in [{ cursor with position? := some (.cursor "WANTED") },
      { cursor with maxOffset := 9 }, { cursor with position? := none }] do
    if let .ok _ := filtered.placeSqlite deployment (some bad) then
      throw (IO.userError "accepted ambiguous cursor")
  if args == ["cursor"] then
    filtered.exportSqlite deployment (some cursor)
  else if args == ["number"] then
    filtered.exportSqlite deployment (some { page with
      offset := "offset"
      position? := some (.pageNumber "page")
      maxOffset := 2 })
  else if args == ["skip"] then
    filtered.exportSqlite deployment (some {page with offset := "offset", position? := some (.skip "skip")})
  else if args == ["http"] then
    filtered.exportSqlite deployment (some page)
  else if args == ["sqlite"] then
    filtered.exportSqlite { tables, consistency := .independent }
  else
    mappingSpec.exportModel
