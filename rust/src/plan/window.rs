//! The already ordered input may be a query result or a filtered live
//! mapping. Only matching occurrences advance the offset. A keyset never
//! counts discarded rows or requires the boundary row to still exist.
use std::cmp::Ordering;

pub(crate) enum Start<K> {
    Offset(usize),
    After(K),
}

pub(crate) struct Window<K> {
    pub(crate) start: Start<K>,
    pub(crate) limit: usize,
}

impl<K> Window<K> {
    pub(crate) fn all() -> Self {
        Self {
            start: Start::Offset(0),
            limit: usize::MAX,
        }
    }

    /// Call in order on each eligible row, before taking the requested count.
    pub(crate) fn skip(&mut self, compare: impl FnOnce(&K) -> Ordering) -> bool {
        match &mut self.start {
            Start::Offset(0) => false,
            Start::Offset(left) => {
                *left -= 1;
                true
            }
            Start::After(key) => !compare(key).is_gt(),
        }
    }
}
