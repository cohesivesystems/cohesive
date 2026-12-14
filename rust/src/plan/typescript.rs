//! Project the checked model into a pinned browser client.
use super::{Check, Kind, Plan, Shape, validation};

/// Project a checked revision into a client contract. Domain names are always quoted data.
impl Plan {
    pub fn typescript(&self) -> Check<String> {
        // Emit number literals only if TypeScript tooling can read them exactly.
        const MAX_SAFE: u64 = (1 << 53) - 1;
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
                format!("PartitionKey<{}>", quote(&self.entity)),
                "ReferenceKeys<typeof domain.references>",
            ),
            None => ("null".to_owned(), "string".to_owned(), "never"),
        };
        let read = self.read.as_ref().map_or_else(String::new, |r| {
            format!(
                r#"import {{ bindRead }} from "./runtime.js";
export type ReadResult = {{ {} }};
export const read = bindRead<ReadResult>(app.revision, {});
"#,
                shape(&r.result, None, &[]),
                quote(&r.path)
            )
        });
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
export const app = bind<State, Command, Outcome, Key, References, Event>({{
  entity: {}, operation: {}, post: {}, revision: {}
}});
{read}"#,
            shape(&self.state, None, &self.refinements.state),
            shape(
                &self.command,
                self.validation.as_ref(),
                &self.refinements.command
            ),
            quote(&self.entity),
            quote(&self.operation),
            quote(&self.route),
            quote(&self.revision)
        ))
    }
}
