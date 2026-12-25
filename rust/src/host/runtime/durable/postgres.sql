-- One shared projection and total commit order per application repository.
CREATE TABLE IF NOT EXISTS cohesive_keyed (
    repo text PRIMARY KEY,
    version bigint NOT NULL DEFAULT 0,
    binding text NOT NULL,
    history text
);
CREATE SEQUENCE IF NOT EXISTS cohesive_keyed_fence;
CREATE TABLE IF NOT EXISTS cohesive_branch (
    repo text REFERENCES cohesive_keyed,
    parent text NOT NULL,
    identity text NOT NULL,
    delivery text NOT NULL,
    due_ms bigint,
    enqueued timestamptz NOT NULL DEFAULT statement_timestamp(),
    fence bigint UNIQUE,
    expires timestamptz,
    done boolean NOT NULL DEFAULT false,
    PRIMARY KEY (repo,parent,identity)
);
CREATE INDEX IF NOT EXISTS cohesive_branch_ready ON cohesive_branch(repo,enqueued,parent,identity)
    WHERE NOT done;
