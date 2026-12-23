-- Keep only the latest state for each subscriber and hashed text key.
-- The deployment pin fixes the operator revision. Receipts guard redelivery.
CREATE TABLE IF NOT EXISTS cohesive.flow_cells (
    subscriber text NOT NULL, cell text COLLATE "C" NOT NULL,
    checkpoint jsonb NOT NULL, PRIMARY KEY(subscriber,cell)
);

-- A missing cell means first use. A retained receipt must therefore
-- prevent an accidental delete from making an old key look new.
ALTER TABLE cohesive.stream_receipts ADD COLUMN IF NOT EXISTS scan_cell text COLLATE "C";
DO $install$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid='cohesive.stream_receipts'::regclass
                   AND conname='retained_scan_cell') THEN
        ALTER TABLE cohesive.stream_receipts ADD CONSTRAINT retained_scan_cell
            FOREIGN KEY (subscriber,scan_cell) REFERENCES cohesive.flow_cells;
    END IF;
END $install$;
