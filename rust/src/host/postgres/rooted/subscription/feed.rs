//! PostgreSQL retained page provider. A stream covers one catalog incarnation.
//! A locked tail, not allocation order, gives every reader the same commit order.
//! The producer owns capture. No triggers or replication slots are installed.
use super::{
    Json, PgConnection, PostgresSubscription, Result, SyncPage, database, fingerprint, json,
};
use sqlx::Connection;

pub(super) const INSTALL: &str = r#"
CREATE TABLE IF NOT EXISTS public.cohesive_sync_sources(
    stream text COLLATE "C" PRIMARY KEY,
    epoch uuid UNIQUE NOT NULL DEFAULT gen_random_uuid(),
    contract text NOT NULL,
    baseline jsonb NOT NULL,
    tail bigint NOT NULL DEFAULT 0 CHECK(tail >= 0)
);
CREATE TABLE IF NOT EXISTS public.cohesive_sync_pages(
    epoch uuid REFERENCES public.cohesive_sync_sources(epoch),
    ordinal bigint CHECK(ordinal > 0),
    input_id text COLLATE "C" NOT NULL,
    position bigint NOT NULL CHECK(position > 0),
    page jsonb NOT NULL,
    digest text NOT NULL,
    PRIMARY KEY(epoch,ordinal), UNIQUE(epoch,input_id,position)
);
CREATE TABLE IF NOT EXISTS public.cohesive_sync_receipts(
    epoch uuid REFERENCES public.cohesive_sync_sources(epoch),
    consumer text COLLATE "C",
    binding text NOT NULL,
    ordinal bigint NOT NULL CHECK(ordinal > 0),
    receipt text NOT NULL,
    PRIMARY KEY(epoch,consumer)
);"#;

impl PostgresSubscription<'_> {
    // A retry must observe the exact original baseline. Never reset an existing tail.
    pub(super) async fn seed(&self, db: &mut PgConnection, baseline: Json) -> Result<String> {
        let epoch: Option<String> = sqlx::query_scalar(
            "INSERT INTO public.cohesive_sync_sources AS s(stream,contract,baseline)
             VALUES($1,$2,$3) ON CONFLICT(stream) DO UPDATE SET stream=s.stream
             WHERE s.contract=$2 AND s.baseline=$3 RETURNING epoch::text",
        )
        .bind(&self.binding.stream)
        .bind(&self.contract)
        .bind(baseline)
        .fetch_optional(db)
        .await
        .map_err(database)?;
        epoch.ok_or_else(|| "incompatible retained baseline or source contract".into())
    }

    pub(super) async fn baseline(&self, db: &mut PgConnection) -> Result<(String, Json)> {
        sqlx::query_as(
            "SELECT epoch::text,baseline FROM public.cohesive_sync_sources
             WHERE stream=$1 AND contract=$2",
        )
        .bind(&self.binding.stream)
        .bind(&self.contract)
        .fetch_optional(db)
        .await
        .map_err(database)?
        .ok_or_else(|| "missing or incompatible retained source".into())
    }

    pub(super) async fn append_page(
        &self,
        db: &mut PgConnection,
        epoch: &str,
        page: SyncPage,
    ) -> Result<i64> {
        let input = self.program.input(&page)?;
        let position = i64::try_from(page.position)
            .ok()
            .filter(|n| *n > 0)
            .ok_or("invalid retained position")?;
        let value = json!(page);
        let digest = fingerprint(&value.to_string());
        let mut tx = db.begin().await.map_err(database)?;
        let tail: i64 = sqlx::query_scalar(
            "SELECT tail FROM public.cohesive_sync_sources
             WHERE stream=$1 AND contract=$2 AND epoch=$3::text::uuid FOR UPDATE",
        )
        .bind(&self.binding.stream)
        .bind(&self.contract)
        .bind(epoch)
        .fetch_optional(&mut *tx)
        .await
        .map_err(database)?
        .ok_or("retained source changed")?;
        let last: Option<i64> = sqlx::query_scalar(
            "SELECT max(position) FROM public.cohesive_sync_pages WHERE epoch=$1::text::uuid AND input_id=$2")
            .bind(epoch).bind(input).fetch_one(&mut *tx).await.map_err(database)?;
        let last = last.unwrap_or(0);
        if position <= last {
            let prior = sqlx::query_scalar(
                "SELECT ordinal FROM public.cohesive_sync_pages WHERE epoch=$1::text::uuid
                 AND input_id=$2 AND position=$3 AND digest=$4 AND page=$5",
            )
            .bind(epoch)
            .bind(input)
            .bind(position)
            .bind(&digest)
            .bind(&value)
            .fetch_optional(&mut *tx)
            .await
            .map_err(database)?
            .ok_or("conflicting retained page")?;
            tx.commit().await.map_err(database)?;
            return Ok(prior);
        }
        if position != last + 1 {
            return Err("skipped retained position".into());
        }
        let next = tail.checked_add(1).ok_or("retained log exhausted")?;
        let inserted: Option<bool> = sqlx::query_scalar(
            "INSERT INTO public.cohesive_sync_pages(epoch,ordinal,input_id,position,page,digest)
             VALUES($1::text::uuid,$2,$3,$4,$5,$6)
             RETURNING epoch=$1::text::uuid AND ordinal=$2 AND input_id=$3 AND position=$4 AND page=$5 AND digest=$6")
            .bind(epoch).bind(next).bind(input).bind(position).bind(value).bind(digest)
            .fetch_optional(&mut *tx).await.map_err(database)?;
        let advanced: Option<i64> = sqlx::query_scalar(
            "UPDATE public.cohesive_sync_sources SET tail=$2 WHERE epoch=$1::text::uuid AND tail=$3 RETURNING tail")
            .bind(epoch).bind(next).bind(tail).fetch_optional(&mut *tx).await.map_err(database)?;
        if inserted != Some(true) || advanced != Some(next) {
            return Err("retained append was not persisted".into());
        }
        tx.commit().await.map_err(database)?;
        Ok(next)
    }

    pub(super) async fn next(
        &self,
        db: &mut PgConnection,
        epoch: &str,
        through: i64,
    ) -> Result<Option<SyncPage>> {
        // One snapshot distinguishes idle from a missing page or a replaced source.
        let (tail, page, digest): (i64, Option<Json>, Option<String>) = sqlx::query_as(
            "SELECT s.tail,p.page,
                    CASE WHEN p.input_id=p.page #>> '{changes,0,input}'
                              AND p.position::text=p.page->>'position' THEN p.digest END
             FROM public.cohesive_sync_sources s
             LEFT JOIN public.cohesive_sync_pages p ON s.epoch=p.epoch AND p.ordinal=$4
             WHERE s.stream=$1 AND s.contract=$2 AND s.epoch=$3::text::uuid",
        )
        .bind(&self.binding.stream)
        .bind(&self.contract)
        .bind(epoch)
        .bind(through.checked_add(1).ok_or("retained log exhausted")?)
        .fetch_optional(db)
        .await
        .map_err(database)?
        .ok_or("retained source changed")?;
        if tail == through && page.is_none() {
            return Ok(None);
        }
        let page = page.ok_or("retained page missing or source rewound")?;
        if tail <= through || digest != Some(fingerprint(&page.to_string())) {
            return Err("inconsistent retained log".into());
        }
        serde_json::from_value(page)
            .map(Some)
            .map_err(|_| "invalid retained page".into())
    }

    // This commits independently of the publication. An exact replay reads
    // the same receipt. A different request for that position must fail.
    pub(super) async fn acknowledge(
        &self,
        db: &mut PgConnection,
        epoch: &str,
        through: i64,
        receipt: &str,
    ) -> Result<()> {
        let mut tx = db.begin().await.map_err(database)?;
        let accepted: Option<bool> = sqlx::query_scalar(
            "INSERT INTO public.cohesive_sync_receipts AS r(epoch,consumer,ordinal,receipt,binding)
             SELECT epoch,$2,$3,$4,$7 FROM public.cohesive_sync_sources
             WHERE epoch=$1::text::uuid AND stream=$5 AND contract=$6 AND tail >= $3
               AND ($3=1 OR EXISTS(SELECT 1 FROM public.cohesive_sync_receipts
                                  WHERE epoch=$1::text::uuid AND consumer=$2))
             ON CONFLICT(epoch,consumer) DO UPDATE SET ordinal=$3,receipt=$4
             WHERE r.binding=$7 AND r.ordinal=$3-1
             RETURNING epoch=$1::text::uuid AND consumer=$2 AND ordinal=$3 AND receipt=$4 AND binding=$7",
        )
        .bind(epoch)
        .bind(&self.binding.name)
        .bind(through)
        .bind(receipt)
        .bind(&self.binding.stream)
        .bind(&self.contract).bind(&self.pin)
        .fetch_optional(&mut *tx)
        .await
        .map_err(database)?;
        if accepted != Some(true) {
            let replayed: bool = sqlx::query_scalar(
                "SELECT EXISTS(SELECT 1 FROM public.cohesive_sync_receipts r
                 JOIN public.cohesive_sync_sources s USING(epoch)
                 WHERE r.epoch=$1::text::uuid AND consumer=$2 AND ordinal=$3 AND receipt=$4
                   AND s.stream=$5 AND s.contract=$6 AND s.tail >= $3 AND r.binding=$7)",
            )
            .bind(epoch)
            .bind(&self.binding.name)
            .bind(through)
            .bind(receipt)
            .bind(&self.binding.stream)
            .bind(&self.contract)
            .bind(&self.pin)
            .fetch_one(&mut *tx)
            .await
            .map_err(database)?;
            if !replayed {
                return Err("source rejected settlement".into());
            }
        }
        tx.commit().await.map_err(database)
    }
}
