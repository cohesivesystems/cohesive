//! Project the checked model into a pinned browser client.
use super::{Body, Check, Expr, Kind, Plan, Shape, Value, transitions::Emission, validation};

const MAX_SAFE: u64 = (1 << 53) - 1;

// Deliberately conservative. Only unconditional conjunctions of literal bounds
// constrain every admitted snapshot. A disjunction or a guard is insufficient.
fn state_bound(expr: &Expr<usize>, slot: usize, lower: bool) -> bool {
    use Expr::*;
    match expr {
        Both(a, b) => state_bound(a, slot, lower) || state_bound(b, slot, lower),
        Le(a, b) => {
            let (n, field) = if lower { (a, b) } else { (b, a) };
            matches!((&**n, &**field), (Lit(Value::Integer(v)), Entity(i))
                if *i == slot && v.unsigned_abs() <= MAX_SAFE)
        }
        _ => false,
    }
}

fn check_numbers(
    shape: &Shape,
    refs: &[(String, String)],
    invariant: Option<&Expr<usize>>,
    path: &str,
) -> Check<()> {
    for (slot, (name, kind)) in shape.0.iter().enumerate() {
        match kind {
            Kind::Integer
                if !refs.iter().any(|(n, _)| n == name)
                    && !invariant.is_some_and(|p| {
                        state_bound(p, slot, true) && state_bound(p, slot, false)
                    }) =>
            {
                return Err(format!(
                    "{path}.{name}: unbounded integer, declare a safe JavaScript integer range"
                ));
            }
            Kind::Object(item) | Kind::Optional(item) => {
                check_numbers(item, &[], None, &format!("{path}.{name}"))?
            }
            Kind::Collection(item) => check_numbers(item, &[], None, &format!("{path}.{name}[]"))?,
            _ => (),
        }
    }
    Ok(())
}

// Checked command and snapshot slots can flow directly into integer event fields.
// Derived expressions require their own range evidence before exposure as number.
fn check_events(body: &Body<usize>) -> Check<()> {
    match body {
        Body::Branch(_, a, b) => {
            check_events(a)?;
            check_events(b)
        }
        Body::Emit(Emission::Record(fields), next) => {
            for (name, value) in fields {
                match value {
                    Expr::Lit(Value::Integer(n)) if n.unsigned_abs() > MAX_SAFE => {
                        return Err(format!(
                            "event.{name}: literal exceeds safe JavaScript integers"
                        ));
                    }
                    Expr::Add(..) | Expr::Sub(..) => {
                        return Err(format!(
                            "event.{name}: derived integer requires safe JavaScript range evidence"
                        ));
                    }
                    _ => (),
                }
            }
            check_events(next)
        }
        Body::Set(_, _, next) | Body::Emit(_, next) => check_events(next),
        Body::Ret(_) => Ok(()),
    }
}

impl Plan {
    fn browser_types(&self) -> Check<String> {
        // Emit number literals only if TypeScript tooling can read them exactly.
        let mut refined_values = String::new();
        for spec in &self.refinements.schemas {
            let ty = match spec.bounds {
                validation::Bounds::Range(lo, hi)
                    if lo.unsigned_abs() <= MAX_SAFE && hi.unsigned_abs() <= MAX_SAFE =>
                {
                    "number"
                }
                validation::Bounds::Length(..) => "string",
                _ => {
                    return Err(format!(
                        "{}: bounds exceed safe JavaScript integers",
                        spec.id
                    ));
                }
            };
            if spec.revision > MAX_SAFE {
                return Err(format!(
                    "{}: revision exceeds safe JavaScript integers",
                    spec.id
                ));
            }
            refined_values.push_str(&format!(
                "  readonly {}: {ty};\n",
                serde_json::to_string(&spec.id).unwrap()
            ));
        }
        check_numbers(
            &self.state,
            &self.refinements.state,
            Some(&self.invariant),
            "state",
        )?;
        check_numbers(&self.command, &self.refinements.command, None, "command")?;
        check_events(&self.body)?;
        Ok(refined_values)
    }

    /// Generate an ES module in TypeScript for this exact revision.
    ///
    /// The module imports `./runtime.js` and exports the typed `app` binding.
    /// HTTP calls need no Wasm instance. Local validation and preview use
    /// `app.load` with the corresponding artifact and Wasm bytes.
    ///
    /// # Errors
    ///
    /// Returns a diagnostic when the projection cannot establish exact JavaScript
    /// integers. This includes unbounded command fields and arithmetic event values
    /// without range evidence. Native admission alone permits a wider domain.
    pub fn typescript(&self) -> Check<String> {
        let refined_values = self.browser_types()?;
        let refinements = serde_json::to_string(&self.refinements).unwrap();

        let shape = |s: &Shape, input: Option<&validation::Prepared>, refs: &[(String, String)]| {
            fields(s, input, refs, None)
        };
        let enum_values = self
            .enums
            .values()
            .map(|e| {
                let cases = e
                    .cases
                    .iter()
                    .map(|(_, wire)| quote(wire))
                    .collect::<Vec<_>>()
                    .join(" | ");
                format!("  readonly {}: {cases};", quote(&e.id))
            })
            .collect::<Vec<_>>()
            .join("\n");
        let (event, outcomes) = match &self.outputs {
            Some(spec) => (
                format!("{{ {} }}", shape(&spec.event, None, &[])),
                format!("EnumValues[{}]", quote(&spec.outcome)),
            ),
            None => (
                "string".to_owned(),
                self.outcomes
                    .keys()
                    .map(|s| quote(s))
                    .collect::<Vec<_>>()
                    .join(" | "),
            ),
        };
        let (domain, key, refs) = match &self.domain {
            Some(d) => (
                format!("{} as const", serde_json::to_string(&d.domain).unwrap()),
                if self.collection.is_some() {
                    "string".to_owned()
                } else {
                    format!("PartitionKey<{}>", quote(&self.entity))
                },
                "ReferenceKeys<typeof domain.references>",
            ),
            None => ("null".to_owned(), "string".to_owned(), "never"),
        };
        let (read_type, read_arg, get) = match &self.read {
            Some(r) => (
                format!(
                    "export type ReadResult = {{ {} }};\n",
                    shape(&r.result, None, &[])
                ),
                ", ReadResult",
                format!(", get: {}", quote(&r.path)),
            ),
            None => (String::new(), "", String::new()),
        };
        let (collection_arg, create) = match &self.collection {
            None => (String::new(), String::new()),
            Some(c) => {
                let mut codes = self
                    .guards
                    .iter()
                    .map(|(_, id)| quote(&self.outcomes[id].wire))
                    .collect::<std::collections::BTreeSet<_>>()
                    .into_iter()
                    .collect::<Vec<_>>()
                    .join(" | ");
                if codes.is_empty() {
                    codes.push_str("never");
                }
                (
                    format!(", {{ readonly code: {codes} }}"),
                    format!(", createPath: {}", quote(&c.path)),
                )
            }
        };
        Ok(format!(
            r#"// Generated by cohesive types. Regenerate from the verified artifact.
import {{ bind, type PartitionKey, type ReferenceKeys }} from "./runtime.js";
export const domain = {domain};
export type Key = {key};
export type References = {refs};
export const refinements = {refinements} as const;
export type RefinedValues = {{
{refined_values}}};
export type EnumValues = {{
{enum_values}
}};
export type State = {{ {} }};
export type Command = {{ {} }};
export type Event = {event};
export type Outcome = {outcomes};
{read_type}export const app = bind<State, Command, Outcome, Key, References, Event{read_arg}{collection_arg}>({{
  entity: {}, operation: {}, partitioned: {}, idChars: {}, post: {}, revision: {}{get}{create}
}});
"#,
            shape(&self.state, None, &self.refinements.state),
            shape(
                &self.command,
                self.validation.as_ref(),
                &self.refinements.command
            ),
            quote(&self.entity),
            quote(&self.operation),
            self.domain.is_some() && self.collection.is_none(),
            quote(super::ID_CHARS),
            quote(&self.route),
            quote(&self.revision)
        ))
    }
}

fn quote(s: &str) -> String {
    serde_json::to_string(s).unwrap()
}

fn fields(
    s: &Shape,
    input: Option<&validation::Prepared>,
    refs: &[(String, String)],
    inline: Option<&super::Catalog>,
) -> String {
    s.0.iter()
        .enumerate()
        .map(|(i, (name, k))| {
            let ty = if let Some((_, id)) = refs.iter().find(|(field, _)| field == name) {
                format!("RefinedValues[{}]", serde_json::to_string(id).unwrap())
            } else {
                match k {
                    Kind::Flag => "boolean".to_owned(),
                    Kind::Integer => "number".to_owned(),
                    Kind::Text => "string".to_owned(),
                    Kind::Enum(id) if inline.is_some() => inline.unwrap()[id]
                        .cases
                        .iter()
                        .map(|(_, wire)| quote(wire))
                        .collect::<Vec<_>>()
                        .join(" | "),
                    Kind::Enum(id) => {
                        format!("EnumValues[{}]", serde_json::to_string(id).unwrap())
                    }
                    Kind::Object(item) => format!("{{ {} }}", fields(item, None, &[], inline)),
                    Kind::Optional(item) => {
                        format!("{{ {} }} | null", fields(item, None, &[], inline))
                    }
                    Kind::Collection(item) => {
                        format!("ReadonlyArray<{{ {} }}>", fields(item, None, &[], inline))
                    }
                }
            };
            let defaults = input.map(|v| &v.defaults[i]);
            let optional = if defaults.is_some_and(|d| d.missing.is_some()) {
                "?"
            } else {
                ""
            };
            let nullable = if defaults.is_some_and(|d| d.null.is_some()) {
                " | null"
            } else {
                ""
            };
            format!(
                "readonly {}{optional}: {ty}{nullable}",
                serde_json::to_string(name).unwrap()
            )
        })
        .collect::<Vec<_>>()
        .join("; ")
}

#[cfg(feature = "host")]
impl super::application::Application {
    pub(crate) fn typescript(&self) -> Check<String> {
        use super::application::Action;
        if self.routes.is_empty() {
            return Err("no HTTP endpoints".into());
        }
        let mut out = format!(
            "// Generated HTTP bindings. This catalog runs on the host.\nimport {{ callEndpoint }} from \"./runtime.js\";\nexport const revision = {};\nconst idChars = {};\nexport const app = Object.freeze({{\n",
            quote(&self.revision),
            quote(super::ID_CHARS)
        );
        for route in &self.routes {
            let op = &self.ops[route.operation];
            let mut args = String::new();
            let mut id = "undefined";
            let mut body = "undefined";
            let ty = match &op.action {
                Action::Command(p) => {
                    p.browser_types()?;
                    id = "id";
                    args.push_str(", id: string");
                    if !p.command.0.is_empty() {
                        args.push_str(&format!(
                            ", input: {{ {} }}",
                            fields(&p.command, p.validation.as_ref(), &[], Some(&p.enums))
                        ));
                        body = "input";
                    }
                    let tokens = p
                        .outcomes
                        .values()
                        .map(|r| quote(&r.wire))
                        .collect::<Vec<_>>()
                        .join(" | ");
                    format!("{{ readonly applied: boolean; readonly outcome: {tokens} }}")
                }
                Action::Catalog(q) => {
                    check_numbers(&q.params, &[], None, &route.name)?;
                    check_numbers(&q.result, &[], None, &route.name)?;
                    let params = fields(&q.params, None, &[], Some(&q.enums));
                    args.push_str(&format!(", input: {{ {params} }}"));
                    body = "input";
                    format!(
                        "{{ readonly rows: ReadonlyArray<{{ {} }}> }}",
                        fields(&q.result, None, &[], Some(&q.enums))
                    )
                }
                Action::Query(q) => {
                    let p = self.root(op.root);
                    p.browser_types()?;
                    args.push_str(", id: string");
                    id = "id";
                    format!("{{ {} }}", fields(&q.result, None, &[], Some(&p.enums)))
                }
                Action::Create(_) => "{ readonly id: string }".into(),
                Action::Workflow(program) => {
                    check_numbers(&program.input, &[], None, "workflow")?;
                    let params = fields(&program.input, None, &[], None);
                    args.push_str(&format!(", input: {{ {params} }}"));
                    body = "input";
                    let tokens = program
                        .outcomes
                        .iter()
                        .map(|s| quote(s))
                        .collect::<Vec<_>>()
                        .join(" | ");
                    let failure = if program.can_fail {
                        "; readonly failed?: true"
                    } else {
                        ""
                    };
                    format!("{{ readonly outcome: {tokens}{failure} }}")
                }
            };
            out.push_str(&format!("  [{}]: (origin: string{args}, signal?: AbortSignal) => callEndpoint<{ty}>(origin, revision, {}, {}, idChars, {id}, {body}, signal),\n",
                quote(&route.name),quote(if route.get {"GET"} else {"POST"}),quote(&route.path)));
        }
        Ok(out + "});\n")
    }
}
