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
        let refinements = serde_json::to_string(&self.refinements).unwrap();
        let quote = |s: &str| serde_json::to_string(s).unwrap();
        fn shape(
            s: &Shape,
            input: Option<&validation::Prepared>,
            refs: &[(String, String)],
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
                            Kind::Enum(id) => {
                                format!("EnumValues[{}]", serde_json::to_string(id).unwrap())
                            }
                            Kind::Collection(item) => {
                                format!("ReadonlyArray<{{ {} }}>", shape(item, None, &[]))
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
                self.responses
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
                    .map(|(_, id)| quote(&self.responses[id].wire))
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
