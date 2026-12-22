-- Install before enabling command traffic. The receipt and its outbox entries
-- commit or roll back together, including inside a serial workflow transaction.
LOCK TABLE cohesive.receipts IN SHARE ROW EXCLUSIVE MODE;
CREATE TABLE IF NOT EXISTS cohesive.effect_binding (
    singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
    model text NOT NULL, contracts jsonb NOT NULL, policy jsonb NOT NULL
);
CREATE TABLE IF NOT EXISTS cohesive.effect_outbox (
    instance text NOT NULL, step bigint NOT NULL, ordinal bigint NOT NULL,
    effect text UNIQUE NOT NULL DEFAULT gen_random_uuid()::text,
    event jsonb NOT NULL, attempts integer NOT NULL DEFAULT 0,
    ready_at timestamptz DEFAULT statement_timestamp(),
    leased_until timestamptz, done boolean NOT NULL DEFAULT false,
    failures jsonb NOT NULL DEFAULT '{}',
    PRIMARY KEY(instance,step,ordinal)
);
-- Ordinal zero is reserved for workflow suspensions. Transition emissions
-- have SQL ordinality starting at one. Preserve previously installed queues.
ALTER TABLE cohesive.effect_outbox
    ADD COLUMN IF NOT EXISTS history_index bigint,
    ADD COLUMN IF NOT EXISTS resolution jsonb,
    ADD COLUMN IF NOT EXISTS expires_at timestamptz NOT NULL DEFAULT 'infinity',
    ADD COLUMN IF NOT EXISTS due_ms bigint,
    ADD COLUMN IF NOT EXISTS enabled boolean,
    ADD COLUMN IF NOT EXISTS delivery_id text;
CREATE INDEX IF NOT EXISTS workflow_deadlines ON cohesive.effect_outbox(due_ms)
    WHERE NOT done AND due_ms IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS workflow_delivery ON cohesive.effect_outbox(instance,delivery_id)
    WHERE delivery_id IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS one_suspension ON cohesive.effect_outbox(instance)
    WHERE ordinal=0 AND NOT done;
-- A role can hold one turn per conversation. The mailbox key includes
-- the role and conversation instance, independent of the adapter endpoint.
CREATE UNIQUE INDEX IF NOT EXISTS one_protocol_turn ON cohesive.effect_outbox((event->>'mailbox'))
    WHERE ordinal=0 AND NOT done AND event ? 'protocolTurn';
CREATE INDEX IF NOT EXISTS effect_ready ON cohesive.effect_outbox(ready_at,effect)
    WHERE NOT done AND ready_at IS NOT NULL;
CREATE OR REPLACE FUNCTION cohesive.enqueue_effects() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog AS $$
BEGIN
    INSERT INTO cohesive.effect_outbox(instance,step,ordinal,event)
    SELECT NEW.instance, NEW.step, n, item
    FROM jsonb_array_elements(NEW.decision->'emissions') WITH ORDINALITY AS e(item,n)
    CROSS JOIN cohesive.effect_binding b
    WHERE b.contracts @> jsonb_build_array(jsonb_build_object(
        'operation',NEW.operation,'id',item->>'type','revision',item->'revision'));
    RETURN NEW;
END
$$;
DROP TRIGGER IF EXISTS enqueue_effects ON cohesive.receipts;
CREATE TRIGGER enqueue_effects AFTER INSERT ON cohesive.receipts
FOR EACH ROW WHEN (NEW.decision->'applied'='true'::jsonb
    AND jsonb_typeof(NEW.decision->'emissions')='array')
EXECUTE FUNCTION cohesive.enqueue_effects();

-- A partition child is a private invocation. Its parent owns admission,
-- the stable receipt slot and the decision to cancel an outstanding wait.
CREATE TABLE IF NOT EXISTS cohesive.partition_children (
    owner text COLLATE "C" NOT NULL REFERENCES cohesive.invocations(instance),
    slot bigint NOT NULL,
    child text COLLATE "C" UNIQUE NOT NULL REFERENCES cohesive.invocations(instance),
    progress text COLLATE "C" NOT NULL,
    history_index bigint NOT NULL,
    stop_on text,
    cancelled boolean NOT NULL DEFAULT false,
    PRIMARY KEY(owner,slot)
);

-- An owned invocation has one immutable lifetime across all dispatches.
ALTER TABLE cohesive.partition_children
    ADD COLUMN IF NOT EXISTS deadline_ms bigint,
    ADD COLUMN IF NOT EXISTS cancel_command text,
    ADD COLUMN IF NOT EXISTS group_kind text,
    ADD COLUMN IF NOT EXISTS winner_rank integer;

-- Structured completions retain the child's own record alongside its exit token.
ALTER TABLE cohesive.invocations ADD COLUMN IF NOT EXISTS result_payload jsonb;
