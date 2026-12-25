//! A page owns its total ordering. Sort, uniqueness and strict continuation
//! all compare the same fields, including direction and UTF-16 collation.
use super::{Check, Kind, Node, Row, Shape, Value, wire::Path};
use crate::plan::{
    codec::{Direction, Page, PageColumn},
    expressions::{Field, Read},
    ordinal,
    runtime::QueryError,
    window::{Start, Window},
};
use std::{cmp::Ordering, collections::BTreeSet};

impl<F, S> Node<F, S> {
    pub(super) fn any_operator(&self, test: fn(&Self) -> bool) -> bool {
        test(self)
            || match self {
                Self::Scan(_) => false,
                Self::Page(x, _)
                | Self::SumOver(_, x, ..)
                | Self::Filter(x, _)
                | Self::Project(x, _)
                | Self::Group(x, ..) => x.any_operator(test),
                Self::Join(x, y, ..) | Self::LeftJoin(_, x, y, ..) | Self::Bind(_, x, y, ..) => {
                    x.any_operator(test) || y.any_operator(test)
                }
            }
    }
}

impl Page<PageColumn<Vec<String>>> {
    pub(super) fn prepare(self, rows: &Shape, args: &Shape) -> Check<Page<PageColumn<Path>>> {
        if !(1..=i32::MAX as u64).contains(&self.limit) || self.offset > i32::MAX as u64 {
            return Err("invalid page bounds".into());
        }
        let seek = self.order_by.iter().any(|k| k.boundary.is_some());
        if self.order_by.is_empty() || (seek && self.offset != 0) {
            return Err("expected page keys and no offset with continuation".into());
        }
        let mut seen = BTreeSet::new();
        let mut order_by = Vec::with_capacity(self.order_by.len());
        for key in self.order_by {
            let (field, kind) = key.field.resolve(rows)?;
            if !matches!(kind, Kind::Integer | Kind::Text) || !seen.insert(field.clone()) {
                return Err("expected distinct integer or text page keys".into());
            }
            let boundary = match key.boundary {
                Some(path) => {
                    let (arg, ty) = path.resolve(args)?;
                    if ty != kind {
                        return Err("page boundary type mismatch".into());
                    }
                    Some(arg)
                }
                None if seek => return Err("incomplete page boundary".into()),
                None => None,
            };
            order_by.push(PageColumn {
                field,
                direction: key.direction,
                boundary,
            });
        }
        Ok(Page {
            order_by,
            limit: self.limit,
            offset: self.offset,
        })
    }
}

pub(super) fn compare(keys: &[PageColumn<Path>], row: &Row, other: &Row, seek: bool) -> Ordering {
    for key in keys {
        let rhs = if seek {
            key.boundary.as_ref().expect("complete keyset")
        } else {
            &key.field
        };
        let cmp = match (key.field.read(row), rhs.read(other)) {
            (Value::Text(x), Value::Text(y)) => ordinal(x, y),
            (Value::Integer(x), Value::Integer(y)) => x.cmp(y),
            _ => unreachable!("admitted page types"),
        };
        if !cmp.is_eq() {
            return match key.direction {
                Direction::Asc => cmp,
                Direction::Desc => cmp.reverse(),
            };
        }
    }
    Ordering::Equal
}

impl Page<PageColumn<Path>> {
    fn compare(&self, row: &Row, other: &Row, seek: bool) -> Ordering {
        compare(&self.order_by, row, other, seek)
    }

    pub(super) fn select(&self, mut rows: Vec<Row>, args: &Row) -> Result<Vec<Row>, QueryError> {
        rows.sort_unstable_by(|x, y| self.compare(x, y, false));
        if rows
            .windows(2)
            .any(|pair| self.compare(&pair[0], &pair[1], false).is_eq())
        {
            return Err(QueryError::InvalidPage("non-unique page order".into()));
        }
        let start = if self.order_by[0].boundary.is_some() {
            Start::After(args)
        } else {
            Start::Offset(self.offset as usize)
        };
        let mut window = Window {
            start,
            limit: self.limit as usize,
        };
        let limit = window.limit;
        Ok(rows
            .into_iter()
            .skip_while(|row| window.skip(|key| self.compare(row, key, true)))
            .take(limit)
            .collect())
    }
}

// Sort only positions. Keep input encounter order observable to later operators.
// i128 holds every exact sum over the admitted input budget.
pub(super) fn sum_over(
    rows: &mut [Row],
    name: &str,
    field: &Path,
    parts: &[PageColumn<Path>],
    order: &[PageColumn<Path>],
) -> Result<(), QueryError> {
    let mut positions: Vec<_> = (0..rows.len()).collect();
    let cmp =
        |keys: &[PageColumn<Path>], i: usize, j: usize| compare(keys, &rows[i], &rows[j], false);
    positions.sort_unstable_by(|&i, &j| cmp(parts, i, j).then_with(|| cmp(order, i, j)));
    let mut values = vec![0; rows.len()];
    let checked = |n| i64::try_from(n).map_err(|_| QueryError::Overflow(name.into()));
    for group in positions.chunk_by(|&i, &j| cmp(parts, i, j).is_eq()) {
        if !order.is_empty()
            && group
                .windows(2)
                .any(|pair| cmp(order, pair[0], pair[1]).is_eq())
        {
            return Err(QueryError::InvalidWindow(name.into()));
        }
        let mut sum = 0i128;
        for &i in group {
            if !order.is_empty() {
                values[i] = checked(sum)?;
            }
            let Value::Integer(n) = field.read(&rows[i]) else {
                unreachable!("bound integer")
            };
            sum += i128::from(*n);
        }
        if order.is_empty() {
            let total = checked(sum)?;
            for &i in group {
                values[i] = total;
            }
        }
    }
    for (row, value) in rows.iter_mut().zip(values) {
        row.insert(0, Value::Integer(value));
    }
    Ok(())
}
