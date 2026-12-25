//! Independent, bounded observations. SQL chooses the fields and snapshot
//! boundary. The same interpreter owns reference failures and selection for
//! live sources and for the in-memory reference input.
use super::{Check, Json, Kind, Object, RootedPlan, Window, strict};
use crate::plan::query::live::{QueryCommand, QueryDialect, QueryDriver, QueryLimits};
use std::{collections::BTreeMap, time::Instant};

impl RootedPlan {
    /// Resource names in first-use order, once per statement. Paths and
    /// credentials belong to the host, outside the exported placement.
    pub fn domains(&self) -> impl Iterator<Item = &str> {
        self.scans.iter().map(|s| s.domain.as_str())
    }

    /// Read every domain afresh. Supply the drivers in [Self::domains] order
    /// and a JSON object of named optional text arguments. Limits cover the
    /// combined encoded input and the entire database acquisition interval.
    /// # Errors
    /// Invalid bindings, malformed inputs, incomplete reads or exhausted
    /// budgets fail the invocation. No prefix is returned.
    pub async fn execute_live<D: QueryDriver>(
        &self,
        drivers: &[D],
        limits: QueryLimits,
        bytes: &[u8],
    ) -> Check<Json> {
        let request = strict::request_object(bytes).map_err(|_| "expected mapping arguments")?;
        self.read_live(drivers, limits, &request, Window::all())
            .await
            .map(super::Mapped::into_json)
    }

    pub(crate) async fn read_live<D: QueryDriver>(
        &self,
        drivers: &[D],
        limits: QueryLimits,
        request: &Object,
        window: Window<i64>,
    ) -> Check<super::Mapped> {
        self.check_drivers(drivers, limits)?;
        if request.keys().any(|name| !self.is_argument(name)) {
            return Err("unexpected mapping argument".into());
        }
        let args = self.arguments(request)?;
        let inputs: Vec<_> = self.spec.inputs().collect();
        let mut bags = vec![Vec::new(); inputs.len()];
        let mut ordered = BTreeMap::new();
        let mut rows = limits.max_rows;
        let mut remaining = limits.max_bytes;
        let start = Instant::now();
        for (scan, driver) in self.scans.iter().zip(drivers) {
            let timeout = limits
                .timeout
                .checked_sub(start.elapsed())
                .ok_or("mapping acquisition timed out")?;
            QueryCommand::scan(&scan.sql, timeout)
                .stream(driver, |raw| {
                    rows = rows
                        .checked_sub(1)
                        .ok_or("mapping input row limit exceeded")?;
                    remaining = remaining
                        .checked_sub(raw.len())
                        .ok_or("mapping input byte limit exceeded")?;
                    let (slot, ordinal, values): (usize, Option<i64>, Vec<Json>) =
                        serde_json::from_slice(raw).map_err(|_| "invalid SQLite mapping row")?;
                    if !scan.slots.contains(&slot) || (slot == 0) != ordinal.is_some() {
                        return Err("invalid mapping source or ordinal".into());
                    }
                    let input = inputs[slot];
                    if values.len() != input.fields.0.len() {
                        return Err(format!("{}: incomplete SQLite row", input.name));
                    }
                    let mut item = Object::new();
                    for ((name, kind), v) in input.fields.0.iter().zip(values) {
                        let value = if *kind == Kind::Flag {
                            match v.as_i64() {
                                Some(bit @ (0 | 1)) => Json::Bool(bit == 1),
                                _ => {
                                    return Err(format!(
                                        "{}: expected integer flag {name}",
                                        input.name
                                    ));
                                }
                            }
                        } else {
                            v
                        };
                        item.insert(name.clone(), value);
                    }
                    let row = Json::Object(item);
                    if let Some(position) = ordinal {
                        if ordered.insert(position, row).is_some() {
                            return Err("duplicate mapping root ordinal".into());
                        }
                    } else {
                        bags[slot].push(row);
                    }
                    Ok(())
                })
                .await
                .map_err(|reason| format!("{}: {reason}", scan.domain))?;
        }
        // The physical ordinal is the unique order witness, even when the
        // projection hides every identity. Preserve it only for HTTP windows.
        let ordinals = if window.limit == usize::MAX {
            Vec::new()
        } else {
            ordered.keys().copied().collect()
        };
        bags[0] = ordered.into_values().collect();
        let snapshot = inputs
            .into_iter()
            .zip(bags)
            .map(|(i, bag)| (i.name.clone(), Json::Array(bag)))
            .collect();
        self.evaluate(&snapshot, &args, window, &ordinals)
    }

    pub(crate) fn check_drivers<D: QueryDriver>(
        &self,
        drivers: &[D],
        limits: QueryLimits,
    ) -> Check<()> {
        if drivers.is_empty()
            || drivers.len() != self.scans.len()
            || self
                .domains()
                .zip(drivers)
                .any(|(domain, d)| d.domain() != domain || d.dialect() != QueryDialect::Sqlite)
        {
            return Err("expected one SQLite driver per declared domain".into());
        }
        if limits.max_rows == 0 || limits.max_bytes == 0 || limits.timeout.is_zero() {
            return Err("positive database limits required".into());
        }
        Ok(())
    }
}
