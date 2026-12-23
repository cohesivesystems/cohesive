//! Compile refinement and command rules once. Admission is independent of storage and transport.
pub(crate) use super::runtime::Issues;
use super::runtime::{ISSUE_LIMIT, InputCode, Issue, IssueCode};
use super::{Bindings, Catalog, Check, Expr, Kind, Object, Plan, Row, Shape, Value, expect};
use serde_json::Value as Json;

pub(super) use super::codec::{Bounds, Refinement, Refinements, Rule, Validation as Contract};
use super::codec::{Substitution, Test, Trigger};

// The generated representation preserves declaration order. Check catalog
// identity and binding order before selecting field slots for execution.
impl Refinements {
    pub(super) fn validate(&self) -> Check<()> {
        let mut previous = "";
        for r in &self.schemas {
            if r.id.as_str() <= previous
                || r.revision == 0
                || r.code.is_empty()
                || r.message.is_empty()
            {
                return Err(format!(
                    "invalid, unordered or duplicate refinement '{}'",
                    r.id
                ));
            }
            if !self
                .state
                .iter()
                .chain(&self.command)
                .any(|(_, id)| id == &r.id)
            {
                return Err(format!("unused refinement '{}'", r.id));
            }
            previous = &r.id;
        }
        Ok(())
    }
    pub(super) fn find(&self, id: &str) -> Option<&Refinement> {
        self.schemas
            .binary_search_by(|r| r.id.as_str().cmp(id))
            .ok()
            .map(|i| &self.schemas[i])
    }
    pub(super) fn same_state(&self, other: &Self) -> bool {
        self.state == other.state
            && self
                .state
                .iter()
                .all(|(_, id)| self.find(id) == other.find(id))
    }
    pub(super) fn rules(
        &self,
        shape: &Shape,
        refs: &[(String, String)],
    ) -> Check<Vec<Rule<usize>>> {
        let mut rules = Vec::with_capacity(refs.len());
        let mut previous = None;
        for (name, id) in refs {
            let (field, kind) = shape.resolve(name)?;
            if previous.is_some_and(|i| i >= field) {
                return Err(format!("{name}: unordered or duplicate refinement binding"));
            }
            previous = Some(field);
            let r = self
                .find(id)
                .ok_or_else(|| format!("{name}: unknown refinement '{id}'"))?;
            let test = match r.bounds {
                Bounds::Range(lo, hi) if lo <= hi && kind == Kind::Integer => Test::Range(lo, hi),
                Bounds::Length(lo, hi) if lo <= hi && kind == Kind::Text => Test::Length(lo, hi),
                _ => return Err(format!("{name}: incompatible bounds or type for '{id}'")),
            };
            rules.push(Rule {
                field,
                code: r.code.clone(),
                message: r.message.clone(),
                test,
            });
        }
        Ok(rules)
    }
}

#[derive(Default, Clone)]
pub(super) struct Defaults {
    pub(super) missing: Option<Value>,
    pub(super) null: Option<Value>,
}

pub(super) struct Prepared {
    pub(super) defaults: Vec<Defaults>,
    rules: Vec<Rule<usize>>,
}

impl Contract {
    pub(super) fn prepare(
        self,
        command: &Shape,
        enums: &Catalog,
        refinements: &Refinements,
    ) -> Check<Prepared> {
        let mut defaults = vec![Defaults::default(); command.0.len()];
        for Substitution(field, trigger, raw) in self.defaults {
            let (i, k) = command.resolve(&field)?;
            let value = check_scalar(raw, &k, enums)
                .map_err(|(_, msg)| format!("{field}: invalid default, {msg}"))?;
            let slot = match trigger {
                Trigger::Missing => &mut defaults[i].missing,
                Trigger::Null => &mut defaults[i].null,
            };
            if slot.replace(value).is_some() {
                return Err(format!("{field}: duplicate default"));
            }
        }
        let bindings = Bindings {
            arithmetic: false,
            state: &Shape(vec![]),
            command,
            enums,
        };
        let mut rules = refinements.rules(command, &refinements.command)?;
        let mut ids: std::collections::BTreeSet<_> =
            rules.iter().map(|r| (r.field, r.code.clone())).collect();
        for Rule {
            field,
            code,
            message,
            test,
        } in self.rules
        {
            let (i, k) = command.resolve(&field)?;
            if code.is_empty() || message.is_empty() || !ids.insert((i, code.clone())) {
                return Err(format!("{field}: invalid or duplicate input rule '{code}'"));
            }
            let test = match test {
                Test::Predicate(e) => Test::Predicate(
                    bindings
                        .checked(e, Kind::Flag)
                        .map_err(|e| format!("{field}: {code}: {e}"))?,
                ),
                Test::Length(lo, hi) if lo <= hi && k == Kind::Text => Test::Length(lo, hi),
                Test::Count(lo, hi) if lo <= hi && matches!(k, Kind::Collection(_)) => {
                    Test::Count(lo, hi)
                }
                _ => return Err(format!("{field}: incompatible bounds or type for '{code}'")),
            };
            rules.push(Rule {
                field: i,
                code,
                message,
                test,
            });
        }
        Ok(Prepared { defaults, rules })
    }
}

fn pointer(name: &str) -> String {
    format!("/{}", name.replace('~', "~0").replace('/', "~1"))
}

impl Issues {
    pub(crate) fn first(self) -> String {
        self.errors.into_iter().next().unwrap().message
    }
    fn push(&mut self, path: String, code: InputCode, message: String) {
        self.record(path, IssueCode::Structural(code), message);
    }

    fn rule(&mut self, path: String, rule: &Rule<usize>) {
        self.record(
            path,
            IssueCode::Rule(rule.code.clone()),
            rule.message.clone(),
        );
    }

    fn record(&mut self, path: String, code: IssueCode, message: String) {
        if self.errors.len() == ISSUE_LIMIT {
            self.truncated = true;
            return;
        }
        self.errors.push(Issue {
            path,
            code,
            message,
        });
    }
}

// One decoder for defaults, snapshots, command fields and collection members.
pub(super) fn scalar(raw: Json, k: &Kind, enums: &Catalog) -> Result<Value, (InputCode, String)> {
    if raw.is_null() {
        return Err((InputCode::Null, "Null is not allowed.".into()));
    }
    let value = match raw {
        Json::String(token) => Value::Text(token),
        _ => serde_json::from_value(raw).map_err(|_| {
            let message = match k {
                Kind::Enum(id) => format!("expected {id} string"),
                _ => format!("expected {k:?} (integers must fit i64)"),
            };
            (InputCode::Type, message)
        })?,
    };
    check_scalar(value, k, enums)
}

// Defaults are already decoded by the generated codec. Apply the same
// kind and token checks to them as to scalars supplied by the caller.
fn check_scalar(value: Value, k: &Kind, enums: &Catalog) -> Result<Value, (InputCode, String)> {
    if let Kind::Enum(id) = k {
        let Value::Text(token) = &value else {
            return Err((InputCode::Type, format!("expected {id} string")));
        };
        if !enums[id].cases.iter().any(|(_, wire)| wire == token) {
            return Err((InputCode::Enum, format!("unknown {id} value")));
        }
    } else {
        let actual = value.kind().map_err(|e| (InputCode::Type, e))?;
        expect(actual, k.clone()).map_err(|e| (InputCode::Type, e))?;
    }
    Ok(value)
}

impl Shape {
    /// Normalize fields first, then run rules whose operands decoded successfully.
    /// Temporary invalid slots let independent checks report useful diagnostics
    /// in the same response. No partially decoded row reaches a decision.
    pub(super) fn decode(
        &self,
        obj: Object,
        enums: &Catalog,
        input: Option<&Prepared>,
    ) -> Result<Row, Issues> {
        let mut issues = Issues::default();
        let row = self.fields(obj, enums, input, &mut issues, None);
        self.validate_row(row, input, issues)
    }

    pub(super) fn validate_row(
        &self,
        row: Row,
        input: Option<&Prepared>,
        mut issues: Issues,
    ) -> Result<Row, Issues> {
        let partial = !issues.errors.is_empty();
        if let Some(input) = input {
            for rule in &input.rules {
                if issues.truncated {
                    break;
                }
                if rule.failed(&row, partial) {
                    issues.rule(pointer(&self.0[rule.field].0), rule);
                }
            }
        }
        if issues.errors.is_empty() {
            Ok(row)
        } else {
            Err(issues)
        }
    }

    fn fields(
        &self,
        mut obj: Object,
        enums: &Catalog,
        input: Option<&Prepared>,
        issues: &mut Issues,
        parent: Option<(&str, usize)>,
    ) -> Row {
        // As in Cohesive.decode, only declared keys survive normalization.
        self.0
            .iter()
            .enumerate()
            .map(|(i, (name, k))| {
                if issues.truncated {
                    return Value::Invalid;
                }
                let path = || match parent {
                    None => pointer(name),
                    Some((list, index)) => format!("{}/{index}{}", pointer(list), pointer(name)),
                };
                let defaults = input.map(|v| &v.defaults[i]);
                let Some(raw) = obj.remove(name) else {
                    if let Some(v) = defaults.and_then(|d| d.missing.as_ref()) {
                        return v.clone();
                    }
                    issues.push(
                        path(),
                        InputCode::Required,
                        format!("missing field '{name}'"),
                    );
                    return Value::Invalid;
                };
                if raw.is_null()
                    && let Some(v) = defaults.and_then(|d| d.null.as_ref())
                {
                    return v.clone();
                }
                if let Kind::Collection(item) = k {
                    let Json::Array(items) = raw else {
                        if raw.is_null() {
                            issues.push(path(), InputCode::Null, "Null is not allowed.".into());
                        } else {
                            issues.push(path(), InputCode::Type, "Expected an array.".into());
                        }
                        return Value::Invalid;
                    };
                    let mut records = Vec::with_capacity(items.len());
                    for (index, raw) in items.into_iter().enumerate() {
                        if issues.truncated {
                            break;
                        }
                        let Json::Object(obj) = raw else {
                            issues.push(
                                format!("{}/{index}", path()),
                                InputCode::Type,
                                "Expected an object.".into(),
                            );
                            records.push(Row::new());
                            continue;
                        };
                        records.push(item.fields(obj, enums, None, issues, Some((name, index))));
                    }
                    return Value::Records(records);
                }
                scalar(raw, k, enums).unwrap_or_else(|(code, msg)| {
                    issues.push(path(), code, format!("{name}: {msg}"));
                    Value::Invalid
                })
            })
            .collect()
    }
}

impl Expr<usize> {
    // Don't report derived failures on operands that couldn't be decoded.
    fn ready(&self, y: &Row) -> bool {
        use Expr::*;
        match self {
            Lit(_) | Case(..) => true,
            Entity(_) => unreachable!("input predicates bind against empty state"),
            Command(i) => !matches!(y[*i], Value::Invalid),
            ScaleBy(a, _) => a.ready(y),
            Eq(a, b) | Le(a, b) | Add(a, b) | Sub(a, b) | Both(a, b) => a.ready(y) && b.ready(y),
            Choose(p, a, b) => p.ready(y) && a.ready(y) && b.ready(y),
        }
    }
}

impl Rule<usize> {
    pub(super) fn failed(&self, y: &Row, partial: bool) -> bool {
        match (&self.test, &y[self.field]) {
            (_, Value::Invalid) => false,
            (Test::Predicate(e), _) => (!partial || e.ready(y)) && e.test(&[], y) != Ok(true),
            (Test::Range(lo, hi), Value::Integer(n)) => !(lo..=hi).contains(&n),
            (Test::Length(lo, hi), Value::Text(s)) => {
                !(*lo as usize..=*hi as usize).contains(&s.encode_utf16().count())
            }
            (Test::Count(lo, hi), Value::Records(items)) => {
                !(*lo as usize..=*hi as usize).contains(&items.len())
            }
            _ => unreachable!("typed size bound"),
        }
    }
}

impl Prepared {
    // A projected row (child or nested command) is already decoded.
    #[cfg(feature = "host")]
    pub(super) fn check_row(&self, row: &Row) -> Check<()> {
        if let Some(rule) = self.rules.iter().find(|r| r.failed(row, false)) {
            return Err(format!("{}: {}", rule.code, rule.message));
        }
        Ok(())
    }
}

impl Plan {
    /// Workflows and imports supply complete typed rows. The projection
    /// resolves every slot, so only the command rules remain to be checked.
    #[cfg(feature = "host")]
    pub(super) fn check_projected_command(&self, row: &Row) -> Check<()> {
        if let Some(input) = &self.validation {
            input.check_row(row)?;
        }
        Ok(())
    }

    #[cfg(feature = "host")]
    pub(super) fn check_workflow_command(&self, row: &Row) -> Check<()> {
        self.check_projected_command(row)
            .map_err(|reason| format!("{}: invalid workflow command ({reason})", self.operation))
    }

    /// Shared command admission for HTTP, validation and preview. The resulting
    /// slots include explicit defaults and exclude undeclared JSON properties.
    pub(crate) fn command_row(&self, raw: Json) -> Result<Row, Issues> {
        let Json::Object(obj) = raw else {
            let mut errors = Issues::default();
            errors.push(
                String::new(),
                InputCode::Type,
                "Expected a command object.".into(),
            );
            return Err(errors);
        };
        self.command
            .decode(obj, &self.enums, self.validation.as_ref())
    }
}

impl Shape {
    /// Materialize commands or inferred nested query rows at the JSON boundary.
    pub(crate) fn normalized(&self, row: Row) -> Object {
        self.0
            .iter()
            .zip(row)
            .map(|((name, k), value)| {
                let json = match (k, value) {
                    (Kind::Object(item) | Kind::Optional(item), Value::Object(fields)) => {
                        Json::Object(item.normalized(fields))
                    }
                    (Kind::Optional(_), Value::Absent) => Json::Null,
                    (Kind::Collection(item), Value::Records(rows)) => Json::Array(
                        rows.into_iter()
                            .map(|r| Json::Object(item.normalized(r)))
                            .collect(),
                    ),
                    (_, scalar) => serde_json::to_value(scalar).expect("admitted scalar"),
                };
                (name.clone(), json)
            })
            .collect()
    }
}
