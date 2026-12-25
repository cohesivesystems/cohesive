//! A scoped lookup is a property of the admitted tree. Resolve the two
//! bindings and their field dependencies once, independently of a provider.
//! The only legal split in this subset is below the final ordered left join.
use super::{
    adapter::Binding,
    batch::Batch,
    placement::{Action, Admission, Limits, RejectionCode, Stage, reject},
    sql::Dialect,
    wire::{Columns, Path},
    *,
};

pub(super) struct Input<'a> {
    pub index: usize,
    pub binding: &'a Binding,
    pub shape: &'a Shape,
    pub partition: usize,
    pub key: usize,
    pub node: String,
}

impl Input<'_> {
    pub fn name(&self, index: usize) -> &str {
        &self.shape.0[index].0
    }

    fn transfer(&self, slots: &BTreeSet<usize>) -> Admission<Vec<String>> {
        slots
            .iter()
            .map(|&i| {
                let field = self.name(i);
                if !self.binding.transfer.contains(field) {
                    return Err(reject(
                        RejectionCode::TransferDenied,
                        &self.node,
                        format!("{}: transfer denied for '{field}'", self.binding.id),
                    ));
                }
                Ok(field.to_owned())
            })
            .collect()
    }
}

pub(super) struct Join<'a> {
    pub right: Input<'a>,
    pub left_key: usize,
    pub label: &'a str,
    pub matched: &'a Columns<Expr<Path>>,
}

impl Join<'_> {
    /// Both renderers need the lookup keys even when projection omits them.
    pub(super) fn dependencies(
        &self,
        left: &mut BTreeSet<usize>,
        path: &str,
    ) -> Admission<BTreeSet<usize>> {
        left.insert(self.left_key);
        let mut right = BTreeSet::from([self.right.key]);
        for (_, expr) in self.matched {
            match expr {
                Expr::Entity(p) if p.len() == 1 => {
                    left.insert(p[0]);
                }
                Expr::Command(p) if p.len() == 1 => {
                    right.insert(p[0]);
                }
                _ => {
                    return Err(reject(
                        RejectionCode::Projection,
                        path,
                        "requires direct column projections",
                    ));
                }
            }
        }
        Ok(right)
    }

    pub(super) fn require_affinity(&self, left: &Input<'_>, path: &str) -> Admission<()> {
        let other = self.right.binding;
        if other.domain != left.binding.domain || !left.binding.adapter.can_join(&other.adapter) {
            return Err(reject(
                RejectionCode::CrossSourceJoin,
                path,
                "left join needs one execution domain and native adapter profile",
            ));
        }
        Ok(())
    }
}

pub(super) struct Lookup<'a> {
    pub left: Input<'a>,
    pub join: Option<Join<'a>>,
    pub required: &'a Columns<Expr<Path>>,
    pub arg: &'a str,
    // A direct flag test stays at the source even for split acquisition.
    pub flag: Option<(usize, bool)>,
    // Include all intermediate result and correlation fields. Scope and
    // filter-only fields stay at their source unless explicitly projected.
    left_slots: BTreeSet<usize>,
    right_slots: BTreeSet<usize>,
}

impl<'a> Input<'a> {
    pub(super) fn resolve(
        q: &'a QueryPlan,
        bindings: &'a BTreeMap<String, Binding>,
        n: &Prepared,
        key: usize,
        node: &str,
    ) -> Admission<Self> {
        let Node::Scan(index) = n else {
            return Err(reject(
                RejectionCode::DerivedInput,
                node,
                "no remote lowering for this derived input",
            ));
        };
        let source = &q.sources[*index];
        let id = &source.entity.id;
        let binding = bindings.get(id.as_str()).ok_or_else(|| {
            reject(
                RejectionCode::UnboundSource,
                node,
                format!("unbound source '{id}'"),
            )
        })?;
        if source.entity.fields.0[key].1 != Kind::Text {
            return Err(reject(
                RejectionCode::KeyType,
                node,
                "indexed lookup requires a text key",
            ));
        }
        Ok(Input {
            index: *index,
            binding,
            shape: &source.entity.fields,
            partition: source.partition,
            key,
            node: node.to_owned(),
        })
    }
}

// For either (a && b) && c or a && (b && c), the innermost right
// sibling on the left spine starts the second conjunct.
fn first_conjunct(mut p: &Expr<Path>) -> (&Expr<Path>, Option<&Expr<Path>>) {
    let mut next = None;
    while let Expr::Both(left, right) = p {
        next = Some(right.as_ref());
        p = left;
    }
    (p, next)
}

/// At most two consecutive, direct (row slot, argument slot) equalities.
/// Consumers that can use only one key take just the first. Stop at any
/// other expression because skipping its evaluation could mask a failure.
pub(super) fn leading_equalities(p: &Expr<Path>) -> impl Iterator<Item = (usize, usize)> {
    let (first, next) = first_conjunct(p);
    std::iter::once(first)
        .chain(next.into_iter().map(|rest| first_conjunct(rest).0))
        .map_while(direct_equality)
        .fuse()
}

pub(super) fn direct_equality(p: &Expr<Path>) -> Option<(usize, usize)> {
    if let Expr::Eq(a, b) = p
        && let (Expr::Entity(a), Expr::Command(b)) | (Expr::Command(b), Expr::Entity(a)) =
            (&**a, &**b)
        && let ([x], [y]) = (a.as_slice(), b.as_slice())
    {
        return Some((*x, *y));
    }
    None
}

pub(super) fn equality(p: &Expr<Path>, node: &str) -> Admission<(usize, usize)> {
    direct_equality(p).ok_or_else(|| {
        reject(
            RejectionCode::Predicate,
            node,
            "requires indexed equality between direct fields of both bindings",
        )
    })
}

pub(super) struct Predicate {
    pub key: usize,
    pub param: usize,
    pub flag: Option<(usize, bool)>,
}

pub(super) fn predicate(p: &Expr<Path>, path: &str) -> Admission<Predicate> {
    // Preserve the mandatory indexed lookup. Only a conjunction with
    // a direct Boolean equality can refine it, in either order.
    let flag_test = |expr: &Expr<Path>| {
        if let Expr::Eq(a, b) = expr
            && let (Expr::Entity(p), Expr::Lit(Value::Flag(v)))
            | (Expr::Lit(Value::Flag(v)), Expr::Entity(p)) = (&**a, &**b)
            && let [slot] = p.as_slice()
        {
            Some((*slot, *v))
        } else {
            None
        }
    };
    let (lookup, flag) = match p {
        Expr::Both(a, b) => match (flag_test(a), flag_test(b)) {
            (Some(f), None) => (&**b, Some(f)),
            (None, Some(f)) => (&**a, Some(f)),
            _ => (p, None),
        },
        _ => (p, None),
    };
    let (key, param) = equality(lookup, path)?;
    Ok(Predicate { key, param, flag })
}

impl<'a> Lookup<'a> {
    pub fn resolve(q: &'a QueryPlan, bindings: &'a BTreeMap<String, Binding>) -> Admission<Self> {
        use Node::*;
        let input = |n: &Prepared, key, node| Input::resolve(q, bindings, n, key, node);
        let unsupported = |n: &Prepared, path| match n {
            Bind(..) => reject(
                RejectionCode::Correlation,
                path,
                "correlation outside a qualified aggregate query",
            ),
            Group(..) => reject(
                RejectionCode::Aggregation,
                path,
                "unsupported aggregate input",
            ),
            _ => reject(
                RejectionCode::Topology,
                path,
                "expected a scoped projection or left join without unrestricted scans",
            ),
        };
        let (driver, required, join, path) = match &q.plan {
            Project(driver, cols) => (driver, cols, None, "root.input"),
            LeftJoin(label, driver, r, p, cols, matched) => {
                let (left_key, key) = equality(p, "root")?;
                let right = input(r, key, "root.right")?;
                (
                    driver,
                    cols,
                    Some(self::Join {
                        right,
                        left_key,
                        label,
                        matched,
                    }),
                    "root.left",
                )
            }
            n => return Err(unsupported(n, "root")),
        };
        let Filter(scan, p) = &**driver else {
            return Err(unsupported(driver, path));
        };
        let Predicate { key, param, flag } = predicate(p, path)?;
        let left = input(
            scan,
            key,
            if join.is_some() {
                "root.left.input"
            } else {
                "root.input.input"
            },
        )?;
        let mut left_slots = BTreeSet::new();
        let mut right_slots = BTreeSet::new();
        for (_, expr) in required {
            let Expr::Entity(p) = expr else {
                return Err(reject(
                    RejectionCode::Projection,
                    "root",
                    "requires direct column projections",
                ));
            };
            left_slots.insert(p[0]);
        }
        if let Some(j) = &join {
            right_slots = j.dependencies(&mut left_slots, "root")?;
            j.right.validate(q, &right_slots)?;
        }
        let filter_only = flag.filter(|(slot, _)| left_slots.insert(*slot));
        left.validate(q, &left_slots)?;
        if let Some((slot, _)) = filter_only {
            left_slots.remove(&slot);
        }
        Ok(Self {
            left,
            join,
            required,
            arg: &q.params.0[param].0,
            flag,
            left_slots,
            right_slots,
        })
    }

    pub fn statement(&self) -> Admission<(Dialect, Stage)> {
        let binding = self.left.binding;
        if let Some(j) = &self.join {
            j.require_affinity(&self.left, "root")?;
        }
        binding.adapter.compile(self, None)
    }

    pub fn split(self, limits: Limits) -> Admission<(Batch, Vec<Stage>)> {
        limits
            .validate()
            .map_err(|e| reject(RejectionCode::Limits, "root", e))?;
        let j = self.join.as_ref().ok_or_else(|| {
            reject(
                RejectionCode::Split,
                "root",
                "batch strategy requires a left join",
            )
        })?;
        let r = &j.right;
        let reader = r.binding.adapter.reader().ok_or_else(|| {
            reject(
                RejectionCode::BatchUnavailable,
                &r.node,
                "right input requires a bounded key reader",
            )
        })?;
        if r.binding.domain == self.left.binding.domain {
            return Err(reject(
                RejectionCode::Domain,
                &r.node,
                "split acquisition requires independent execution domains",
            ));
        }
        if reader.max_key_bytes == 0 || limits.batch_size > reader.max_batch_keys {
            return Err(reject(
                RejectionCode::ReaderLimits,
                &r.node,
                "batch width exceeds reader capacity or key byte limit is zero",
            ));
        }
        let left = self.left.transfer(&self.left_slots)?;
        let right = r.transfer(&self.right_slots)?;
        let (_, driver) = self
            .left
            .binding
            .adapter
            .compile(&self, Some((&self.left_slots, limits.rows)))?;
        let steps = vec![
            driver,
            Stage::local("root.left", Action::Transfer { fields: left }),
            Stage::local(
                "root",
                Action::DistinctKeys {
                    field: self.left.name(j.left_key).to_owned(),
                },
            ),
            Stage {
                node: "root.right".into(),
                location: r.binding.domain.clone(),
                action: Action::PartitionBatch {
                    key: r.name(r.key).to_owned(),
                    batch_size: limits.batch_size,
                    max_key_bytes: reader.max_key_bytes,
                    fields: right,
                },
            },
            Stage::local(
                "root",
                Action::OrderedLeftJoin {
                    limits,
                    work_limit: QueryPlan::WORK_LIMIT,
                },
            ),
        ];
        Ok((
            Batch {
                limits,
                left: self.left_slots,
                right: self.right_slots,
                left_key: j.left_key,
                right_key: r.key,
                source: r.index,
                max_key_bytes: reader.max_key_bytes,
            },
            steps,
        ))
    }
}
