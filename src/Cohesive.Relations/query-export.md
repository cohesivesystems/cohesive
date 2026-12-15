# Discover and export typed queries

QueryModel.Definition is the complete ordered catalog of registered compilation requests.
Read it after construction. This freezes registration without selecting a provider.
Use Queries.WithInput<T>(...).Array or SingleOrDefault to register a query.
Use Query(existingTypedQuery) to include one built elsewhere.

```csharp
var requests = queries.Definition;
var documents = requests.Select(r =>
    RelationQueryJsonSerializer.Serialize(r.DefinitionDocument));
```

Use Cohesive.Relations.Serialization. Export these documents with their ShapeDocuments
and RelationshipCatalogDocument dependencies via SemanticWorkspaceExport.WriteDocuments.
Deduplicate shared dependencies. Avoid enumerating individual properties by hand.

Rebuild and refresh the export after edits. Obtain a fresh workspace snapshot, resolve the
authored query ID and use the returned identity for inspect or check. A missing match can
mean the producer omitted a definition. The server sees only exported documents.
