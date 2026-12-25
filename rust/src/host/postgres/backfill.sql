-- One deployment-pinned import per coordinator. Install offline on upgrade.
CREATE TABLE IF NOT EXISTS cohesive.backfills (
    batch text COLLATE "C" PRIMARY KEY,
    paused boolean NOT NULL DEFAULT false,
    imported bigint NOT NULL DEFAULT 0,
    total bigint NOT NULL CHECK (total > 0),
    rate integer NOT NULL CHECK (rate > 0),
    cursor integer,
    due timestamptz NOT NULL DEFAULT clock_timestamp(),
    CHECK (imported BETWEEN 0 AND total),
    CHECK ((imported = 0) = (cursor IS NULL))
);
