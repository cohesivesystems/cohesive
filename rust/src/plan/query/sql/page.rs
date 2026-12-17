//! Lower a terminal page over one scoped source. A LIMIT may hide duplicate
//! tuples, so certify the complete input order before emitting any SQL.
use super::*;
use crate::plan::codec::{Direction, Page, PageColumn, placement::PageIndex};
use crate::plan::query::{access, adapter::Binding, placement::unsupported_page};

/// Both the index candidate and ORDER BY use these resolved source terms.
/// Equality terms have no scan direction requirement.
struct Term {
    name: String,
    column: String,
    direction: Direction,
    bound: Option<String>,
}

impl Term {
    fn sql(&self, qualifier: &str) -> String {
        let direction = match self.direction {
            Direction::Asc => "ASC",
            Direction::Desc => "DESC",
        };
        format!("{qualifier}{} {direction}", self.column)
    }

    fn comparison(&self) -> &'static str {
        match self.direction {
            Direction::Asc => ">",
            Direction::Desc => "<",
        }
    }
}

// The caller binds all arguments in forward order before building a suffix.
// Row comparisons are strict and directly seekable for uniform directions.
// For mixed directions expose the leading inclusive range to the optimizer
// and resolve equal leading keys with the full strict predicate.
fn seek(keys: &[Term]) -> Option<String> {
    let first = &keys[0];
    let start = first.bound.as_ref()?;
    let op = first.comparison();
    if keys.len() == 1 {
        return Some(format!("l.{} {op} {start}", first.column));
    }
    if keys.iter().all(|k| k.direction == first.direction) {
        let columns = keys
            .iter()
            .map(|k| format!("l.{}", k.column))
            .collect::<Vec<_>>()
            .join(", ");
        let args = keys
            .iter()
            .map(|k| k.bound.as_deref().expect("complete boundary"))
            .collect::<Vec<_>>()
            .join(", ");
        return Some(format!("({columns}) {op} ({args})"));
    }
    let mut suffix = String::new();
    for k in keys.iter().rev() {
        let arg = k.bound.as_ref().expect("complete boundary");
        let col = &k.column;
        let strict = format!("l.{col} {} {arg}", k.comparison());
        suffix = if suffix.is_empty() {
            strict
        } else {
            format!("({strict} OR (l.{col} = {arg} AND {suffix}))")
        };
    }
    Some(format!("l.{} {op}= {start} AND {suffix}", first.column))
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
) -> Admission<(Dialect, Stage)> {
    let fail = |reason| reject(RejectionCode::Pagination, "root", reason);
    let (driver, projection, path) = match input {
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
    let evidence = table
        .page_access
        .as_ref()
        .ok_or_else(|| fail("ordered pages require pageAccess evidence"))?;
    if page.limit > 1000 {
        return Err(fail("native page limit exceeds 1000 rows"));
    }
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
    let mut prefix = vec![partition];
    if key != partition {
        prefix.push(key);
    }
    if let Some((slot, _)) = flag {
        slots.insert(slot);
        prefix.push(slot);
    }
    source.validate_mapping(q, &slots)?;
    let relation = Relation {
        source: &source,
        table,
        alias: "l",
    };
    let mut params = Slots::default();
    let arg = filter.map(|p| q.params.0[p.param].0.as_str());
    let mut predicate = relation.predicate(dialect, &mut params, arg, flag);
    let fixed = prefix.len();
    if fixed + page.order_by.len() > 32 {
        return Err(fail("native page index exceeds 32 keys"));
    }
    let term = |slot: usize, direction, bound| {
        let column = relation.column_name(slot);
        Term {
            name: source.name(slot).into(),
            column: if source.shape.0[slot].1 == Kind::Text {
                dialect.binary(column)
            } else {
                column
            },
            direction,
            bound,
        }
    };
    let mut terms = prefix
        .into_iter()
        .map(|i| term(i, Direction::Asc, None))
        .collect::<Vec<_>>();
    for k in &page.order_by {
        let [pos] = k.field.as_slice() else {
            return Err(fail("page requires direct ordering fields"));
        };
        let slot = fields[*pos].1;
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
        let bound = match k.boundary.as_deref() {
            None => None,
            Some([i]) => Some(params.bind(Parameter::Argument(q.params.0[*i].0.clone()))),
            _ => return Err(fail("page requires direct boundary parameters")),
        };
        terms.push(term(slot, k.direction, bound));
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
    let ordered = &evidence.ordered_indexes;
    *advice = Some(PageIndex {
        source: source.binding.id.clone(),
        keys: terms
            .iter()
            .map(|k| (k.name.clone(), k.direction))
            .collect(),
        key_sql: terms
            .iter()
            .map(|k| k.sql(""))
            .collect::<Vec<_>>()
            .join(", "),
        covered: ordered.iter().any(|index| covers(index, &terms, fixed)),
    });
    let scoped = if partition == key { 1 } else { 2 };
    if !ordered
        .iter()
        .any(|index| covers(index, &terms[..scoped], scoped))
    {
        source.require_index()?;
    }
    let keys = &terms[fixed..];
    if let Some(after) = seek(keys) {
        predicate += &format!(" AND {after}");
    }
    let order = keys
        .iter()
        .map(|k| k.sql("l."))
        .collect::<Vec<_>>()
        .join(", ");
    let select = dialect.object(
        fields
            .iter()
            .map(|(name, slot)| relation.field(dialect, name, *slot))
            .collect::<Admission<_>>()?,
    )?;
    let from = relation.table_name();
    let mut statement = format!(
        "SELECT {select} FROM {from} WHERE {predicate} ORDER BY {order} LIMIT {}",
        page.limit
    );
    if page.offset != 0 {
        statement += &format!(" OFFSET {}", page.offset);
    }
    Ok((
        dialect,
        Stage {
            node: "root".into(),
            location: source.binding.domain.clone(),
            action: Action::Statement(Statement {
                statement,
                parameters: params.0,
                aggregate: None,
            }),
        },
    ))
}
