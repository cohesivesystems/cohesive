-- One bounded journal, at most one dispatchable effect and one parallel wait.
CREATE TABLE IF NOT EXISTS cohesive_schedule (
    instance text PRIMARY KEY,
    revision text NOT NULL,
    journal text NOT NULL,
    effect text,
    deadline_ms bigint,
    fence bigint NOT NULL DEFAULT 0,
    leased_until timestamptz,
    ready_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS cohesive_schedule_ready
    ON cohesive_schedule(revision, ready_at, instance) WHERE effect IS NOT NULL;
CREATE INDEX IF NOT EXISTS cohesive_schedule_deadline
    ON cohesive_schedule(revision, deadline_ms) WHERE deadline_ms IS NOT NULL;
CREATE TABLE IF NOT EXISTS cohesive_schedule_upgrade (
    instance text REFERENCES cohesive_schedule,
    old_revision text NOT NULL,
    new_revision text NOT NULL,
    history_length integer NOT NULL,
    PRIMARY KEY(instance, old_revision)
);
