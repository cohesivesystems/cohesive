-- Apply to existing automatic PostgreSQL journals before starting the new worker.
ALTER TABLE cohesive.invocations
    ADD COLUMN IF NOT EXISTS cancellation jsonb NOT NULL DEFAULT '{}',
    ADD COLUMN IF NOT EXISTS cancel_state text NOT NULL DEFAULT 'none'
        CHECK (cancel_state IN ('none','requested','active','cancelled','failed'));
