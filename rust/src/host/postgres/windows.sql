-- Only installed for deployments with event-time scans. Progress survives
-- even when every window has closed. The worker already locks this row.
ALTER TABLE cohesive.consumer_control ADD COLUMN IF NOT EXISTS watermark_ms
    bigint NOT NULL DEFAULT 0 CHECK (watermark_ms >= 0);
CREATE INDEX IF NOT EXISTS closed_scan_windows ON cohesive.flow_cells
    (subscriber, ((checkpoint->>'startMs')::bigint));
CREATE INDEX IF NOT EXISTS retained_scan_receipts ON cohesive.stream_receipts
    (subscriber, scan_cell) WHERE scan_cell IS NOT NULL;
