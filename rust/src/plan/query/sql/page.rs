//! Lower a terminal page over a scoped relation. A LIMIT may hide duplicate
//! tuples, so certify the complete input order before emitting any SQL.
use super::*;
use crate::plan::codec::{
    Direction, Page, PageColumn,
    placement::{PageAccess, PageIndex, PageInput},
};
use crate::plan::query::{access, adapter::Binding, placement::unsupported_page};

pub(super) mod grouped;

type Window = Page<PageColumn<Path>>;
type Inputs = BTreeMap<String, PageInput>;

fn fail(reason: &str) -> placement::Issue {
    reject(RejectionCode::Pagination, "root", reason)
}

fn evidence(table: &Table) -> Admission<&PageAccess> {
    table
        .page_access
        .as_ref()
        .ok_or_else(|| fail("ordered pages require pageAccess evidence"))
}

fn boundary(q: &QueryPlan, k: &PageColumn<Path>) -> Admission<Option<Sql>> {
    match k.boundary.as_deref() {
        None => Ok(None),
        Some([i]) => Ok(Some(argument(&q.params.0[*i].0))),
        _ => Err(fail("page requires direct boundary parameters")),
    }
}

// Page validation already checks complete boundaries and i32 frame bounds.
fn window(query: Select, terms: &[Term], page: &Window) -> Select {
    let query = query
        .ordered(terms.iter().map(|k| k.order(true)))
        .limit(Sql::Number(page.limit as i64))
        .offset(page.offset);
    if terms[0].bound.is_some() {
        query.after(
            terms
                .iter()
                .map(|k| k.bound.clone().expect("complete boundary"))
                .collect(),
        )
    } else {
        query
    }
}

fn prefix(source: &Input<'_>, flag: Option<(usize, bool)>) -> Vec<usize> {
    let mut slots = vec![source.partition];
    if source.partition != source.key {
        slots.push(source.key);
    }
    if let Some((slot, _)) = flag {
        slots.push(slot);
    }
    slots
}

impl Relation<'_> {
    fn term(&self, slot: usize, direction: Direction, bound: Option<Sql>) -> Term {
        Term {
            name: self.source.name(slot).into(),
            column: self.physical_name(slot).into(),
            text: self.source.shape.0[slot].1 == Kind::Text,
            direction,
            bound,
        }
    }
}

// Equality-only probes can use the original scoped index. Other proposals
// need field order, direction and collation evidence from the deployment.
fn recommend(source: &Input<'_>, terms: &[Term], fixed: usize) -> Admission<PageIndex> {
    let (dialect, table) = source
        .binding
        .adapter
        .native()
        .expect("validated SQL source");
    Ok(PageIndex {
        source: source.binding.id.clone(),
        keys: terms
            .iter()
            .map(|k| (k.name.clone(), k.direction))
            .collect(),
        key_sql: dialect
            .index_keys(&terms.iter().map(|k| k.order(false)).collect::<Vec<_>>())
            .map_err(construction)?,
        covered: table
            .page_access
            .as_ref()
            .is_some_and(|a| a.ordered_indexes.iter().any(|i| covers(i, terms, fixed))),
    })
}

fn supporting(source: &Input<'_>, slots: &[usize], fixed: usize) -> Admission<PageIndex> {
    if slots.len() > 32 {
        return Err(fail("native page index exceeds 32 keys"));
    }
    let (_, table) = source
        .binding
        .adapter
        .native()
        .expect("validated SQL source");
    let relation = Relation {
        source,
        table,
        alias: "s",
    };
    let terms = slots
        .iter()
        .map(|&slot| relation.term(slot, Direction::Asc, None))
        .collect::<Vec<_>>();
    recommend(source, &terms, fixed)
}

// A left row can be absent on the right or match once. More matches
// duplicate all required columns. Only a later GROUP BY can restore a key.
fn probe(right: &Input<'_>, unique: bool, inputs: &mut Inputs) -> Admission<()> {
    let (_, table) = right.binding.adapter.native().expect("qualified join");
    if unique
        && !table.page_access.as_ref().is_some_and(|access| {
            let key = &access.unique_within_partition;
            right.key != right.partition && key.len() == 1 && key.contains(right.name(right.key))
        })
    {
        return Err(reject(
            RejectionCode::Pagination,
            &right.node,
            "paging joined rows requires a partition-unique right lookup key",
        ));
    }
    let fields = prefix(right, None);
    let mut index = supporting(right, &fields, fields.len())?;
    index.covered = right.indexed();
    inputs.insert(right.node.clone(), PageInput::JoinLookup { index });
    Ok(())
}

/// Both the index candidate and ORDER BY use these resolved source terms.
/// Equality terms have no scan direction requirement.
struct Term {
    name: String,
    column: String,
    text: bool,
    direction: Direction,
    bound: Option<Sql>,
}

impl Term {
    fn order(&self, qualified: bool) -> Order {
        let mut key = if qualified {
            col("l", &self.column)
        } else {
            field(&self.column)
        };
        if self.text {
            key = key.binary_text();
        }
        match self.direction {
            Direction::Asc => Order::Asc(key),
            Direction::Desc => Order::Desc(key),
        }
    }
}

// An index may be scanned backwards, but every varying key must then
// reverse together. Additional trailing index columns do not change order.
fn covers(index: &[(String, Direction)], terms: &[Term], fixed: usize) -> bool {
    index.len() >= terms.len()
        && index
            .iter()
            .zip(terms)
            .all(|((field, _), k)| *field == k.name)
        && [true, false].into_iter().any(|forward| {
            index[fixed..]
                .iter()
                .zip(&terms[fixed..])
                .all(|((_, direction), k)| (*direction == k.direction) == forward)
        })
}

pub(in crate::plan::query) fn compile(
    q: &QueryPlan,
    bindings: &BTreeMap<String, Binding>,
    input: &Prepared,
    page: &Page<PageColumn<Path>>,
    advice: &mut Option<PageIndex>,
    inputs: &mut Inputs,
) -> Admission<(Dialect, Stage)> {
    if page.limit > 1000 {
        return Err(fail("native page limit exceeds 1000 rows"));
    }
    if let Some(plan) = crate::plan::query::aggregate::Plan::resolve(q, bindings)? {
        grouped::verify(&plan, input, page, q, inputs)?;
        return plan.compile(q);
    }
    let mut join = None;
    let (driver, projection, path) = match input {
        Node::LeftJoin(label, l, r, p, cols, matched) => {
            let (left_key, key) = access::equality(p, "root.input")?;
            let right = Input::resolve(q, bindings, r, key, "root.input.right")?;
            join = Some(access::Join {
                right,
                left_key,
                label,
                matched,
            });
            (&**l, Some(cols), "root.input.left")
        }
        Node::Project(n, cols) => (&**n, Some(cols), "root.input.input"),
        n => (n, None, "root.input"),
    };
    let (scan, filter, node) = match driver {
        Node::Filter(n, p) => (&**n, Some(p), format!("{path}.input")),
        n => (n, None, path.to_owned()),
    };
    let Node::Scan(index) = scan else {
        return Err(fail(
            "ordered pages require one direct scan with optional lookup and projection",
        ));
    };
    let filter = filter.map(|p| access::predicate(p, path)).transpose()?;
    let partition = q.sources[*index].partition;
    let key = filter.as_ref().map_or(partition, |p| p.key);
    let source = Input::resolve(q, bindings, scan, key, &node)?;
    let (dialect, table) = source
        .binding
        .adapter
        .native()
        .ok_or_else(|| unsupported_page("root"))?;
    let evidence = evidence(table)?;
    let fields = match projection {
        None => source
            .shape
            .0
            .iter()
            .enumerate()
            .map(|(i, (name, _))| (name, i))
            .collect::<Vec<_>>(),
        Some(cols) => cols
            .iter()
            .map(|(name, e)| {
                if let Expr::Entity(p) = e
                    && let [slot] = p.as_slice()
                {
                    return Ok((name, *slot));
                }
                Err(reject(
                    RejectionCode::Projection,
                    "root.input",
                    "page requires direct column projections",
                ))
            })
            .collect::<Admission<Vec<_>>>()?,
    };
    let flag = filter.as_ref().and_then(|p| p.flag);
    let mut slots = fields
        .iter()
        .map(|(_, slot)| *slot)
        .collect::<BTreeSet<_>>();
    let prefix = prefix(&source, flag);
    if let Some((slot, _)) = flag {
        slots.insert(slot);
    }
    if let Some(j) = &join {
        j.require_affinity(&source, "root.input")?;
        let right_slots = j.dependencies(&mut slots, "root.input")?;
        j.right.validate_mapping(q, &right_slots)?;
        probe(&j.right, true, inputs)?;
    }
    source.validate_mapping(q, &slots)?;
    let relation = Relation {
        source: &source,
        table,
        alias: "l",
    };
    let arg = filter.map(|p| q.params.0[p.param].0.as_str());
    let fixed = prefix.len();
    if fixed + page.order_by.len() > 32 {
        return Err(fail("native page index exceeds 32 keys"));
    }
    let mut terms = prefix
        .into_iter()
        .map(|i| relation.term(i, Direction::Asc, None))
        .collect::<Vec<_>>();
    for k in &page.order_by {
        let [pos] = k.field.as_slice() else {
            return Err(fail("page requires direct ordering fields"));
        };
        // The optional match occupies slot zero. Its contents cannot be
        // required scalar order fields, even when the right key is unique.
        let slot = fields[pos
            .checked_sub(usize::from(join.is_some()))
            .ok_or_else(|| fail("optional page key"))?]
        .1;
        if terms.iter().any(|k| k.name == source.name(slot)) {
            return Err(fail(
                "ordered fields must be distinct from each other and fixed keys",
            ));
        }
        if source.shape.0[slot].1 == Kind::Text
            && !evidence.ascii_fields.contains(source.name(slot))
        {
            return Err(fail(
                "text order needs ASCII evidence in pageAccess.asciiFields",
            ));
        }
        terms.push(relation.term(slot, k.direction, boundary(q, k)?));
    }
    let unique = &evidence.unique_within_partition;
    if unique.is_empty()
        || unique.contains(source.name(partition))
        || !unique
            .iter()
            .all(|field| terms.iter().any(|k| &k.name == field))
    {
        return Err(fail(
            "fixed and ordered fields must cover a nonempty uniqueWithinPartition key excluding the partition",
        ));
    }
    *advice = Some(recommend(&source, &terms, fixed)?);
    source.require_index()?;
    if let Some(j) = &join {
        j.right.require_index()?;
    }
    let base = Select::from(relation.table()).filter(relation.scope(arg, flag));
    let selected = fields
        .iter()
        .map(|(name, slot)| relation.field(name, *slot))
        .collect();
    let (query, _) = relation.project_join(base, selected, join.as_ref());
    let query = window(query, &terms[fixed..], page);
    Ok((
        dialect,
        Stage {
            node: "root".into(),
            location: source.binding.domain.clone(),
            action: Action::Statement(statement(dialect, query, &[], None)?),
        },
    ))
}
