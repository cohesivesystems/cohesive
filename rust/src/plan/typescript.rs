//! Project the checked model into a pinned browser client.
use super::{Body, Check, Expr, Kind, Plan, Shape, Value, transitions::Emission, validation};

pub(crate) const MAX_SAFE: u64 = (1 << 53) - 1;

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
        Body::Emit(Emission::Record(fields) | Emission::Named(_, fields), next) => {
            for (name, value) in fields {
                match value {
                    Expr::Lit(Value::Integer(n)) if n.unsigned_abs() > MAX_SAFE => {
                        return Err(format!(
                            "event.{name}: literal exceeds safe JavaScript integers"
                        ));
                    }
                    Expr::ScaleBy(..) | Expr::Add(..) | Expr::Sub(..) => {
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

// The same exactness limits apply to command and workflow metadata.
fn browser_scalar(spec: &validation::Refinement) -> Check<&'static str> {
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
    Ok(ty)
}

impl Plan {
    fn browser_types(&self) -> Check<String> {
        // Emit number literals only if TypeScript tooling can read them exactly.
        let mut refined_values = String::new();
        for spec in &self.refinements.schemas {
            let ty = browser_scalar(spec)?;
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

    fn decision_client(
        &self,
        revision: &str,
        post: &str,
        read: Option<(&super::reads::Prepared, &str)>,
        create: Option<&str>,
    ) -> Check<String> {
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
                match (&spec.event, &spec.events) {
                    (Some(record), None) => format!("{{ {} }}", shape(record, None, &[])),
                    (None, Some(events)) => events.iter().map(|(target, fields)| format!(
                        "{{ readonly type: {}; readonly revision: {}; readonly payload: {{ {} }} }}",
                        quote(&target.id), target.revision, shape(fields, None, &[]),
                    )).collect::<Vec<_>>().join(" | "),
                    _ => return Err("expected exactly one event contract form".into()),
                },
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
                if create.is_some() {
                    "string".to_owned()
                } else {
                    format!("PartitionKey<{}>", quote(&self.entity))
                },
                "ReferenceKeys<typeof domain.references>",
            ),
            None => ("null".to_owned(), "string".to_owned(), "never"),
        };
        let (read_type, read_arg, get) = match read {
            Some((r, path)) => (
                format!(
                    "export type ReadResult = {{ {} }};\n",
                    shape(&r.result, None, &[])
                ),
                ", ReadResult",
                format!(", get: {}", quote(path)),
            ),
            None => (String::new(), "", String::new()),
        };
        let (collection_arg, create_path) = match create {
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
                    format!(", createPath: {}", quote(c)),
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
  entity: {}, operation: {}, partitioned: {}, idChars: {}, post: {}, revision: {}{get}{create_path}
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
            self.domain.is_some() && create.is_none(),
            quote(super::ID_CHARS),
            quote(post),
            quote(revision)
        ))
    }
}

fn quote(s: &str) -> String {
    serde_json::to_string(s).unwrap()
}

pub(super) fn field_type(k: &Kind, inline: Option<&super::Catalog>) -> String {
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
}

#[cfg(feature = "databases")]
fn view_type(view: &super::view::View, enums: &super::Catalog) -> String {
    use super::codec::Traversal;
    let columns = |fields: &super::view::Columns| {
        fields
            .iter()
            .map(|(label, select)| {
                let mut ty = field_type(&select.kind, Some(enums));
                for (op, _) in select.steps.iter().rev() {
                    match op {
                        Traversal::Each => ty = format!("ReadonlyArray<{ty}>"),
                        Traversal::Optional => ty.push_str(" | null"),
                        Traversal::Require => (),
                    }
                }
                format!("readonly {}: {ty}", quote(label))
            })
            .collect::<Vec<_>>()
            .join("; ")
    };
    let items = format!("ReadonlyArray<{{ {} }}>", columns(&view.items));
    match &view.parent {
        None => items,
        Some((name, parent)) => {
            let mut fields = columns(parent);
            if !fields.is_empty() {
                fields.push_str("; ");
            }
            format!("{{ {fields}readonly {}: {items} }}", quote(name))
        }
    }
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
                field_type(k, inline)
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

use super::application::{Action, Application, Projection, Route};

// A preview binding has one addressable decision and only the public
// read/create endpoints represented by the generated app client.
struct Preview<'a> {
    command: &'a Route,
    read: Option<(&'a super::reads::Prepared, &'a str)>,
    create: Option<&'a str>,
}

impl Application {
    /// Export only the whitelisted fields. Query numbers have passed the
    /// signed i32 view profile before a successful response can be sent.
    #[cfg(feature = "databases")]
    pub(crate) fn view_typescript(&self) -> Check<String> {
        let mut out = format!(
            "// Generated from admitted catalog views.\nimport {{ callEndpoint }} from \"./runtime.js\";\nexport const revision = {};\nexport const views = Object.freeze({{\n",
            quote(&self.revision)
        );
        let mut found = false;
        for route in &self.routes {
            let super::application::HttpBinding::View(view) = &route.binding else {
                continue;
            };
            let Action::Catalog(q) = &self.ops[route.operation].action else {
                return Err("expected catalog view".into());
            };
            found = true;
            let ty = view_type(view, &q.enums);
            let name = quote(&route.name);
            let path = quote(&route.path);
            out.push_str(&format!("  [{name}]: (origin: string, id: string, signal?: AbortSignal) => callEndpoint<{ty} | undefined>(origin, revision, \"GET\", {path}, \"\", id, undefined, signal, \"view\"),\n"));
        }
        if !found {
            return Err("no catalog view endpoints".into());
        }
        out.push_str("});\n");
        Ok(out)
    }

    /// Only the paired workflow surface of a receipt deployment. Its input
    /// profile bounds integers to i32 before admission. No private targets,
    /// entity commands or unbounded model integers are projected.
    #[cfg(feature = "databases")]
    pub(crate) fn workflow_typescript(&self) -> Check<String> {
        let mut out = format!(
            "// Generated from the admitted workflow HTTP pairs.\nimport {{ callEndpoint }} from \"./runtime.js\";\nexport const revision = {};\nconst idChars = {};\nexport const workflows = Object.freeze({{\n",
            quote(&self.revision),
            quote(super::ID_CHARS)
        );
        let mut found = false;
        for route in &self.routes {
            let Some(pair) = route.admission() else {
                continue;
            };
            found = true;
            let Action::Workflow(w) = &self.ops[route.operation].action else {
                return Err("expected workflow HTTP target".into());
            };
            let name = quote(&route.name);
            let path = quote(&route.path);
            if route.get {
                // Preserve the correlation. A masked failure never inhabits
                // the success union. null is pending, undefined is unknown.
                let mut cases = vec!["null".into(), "undefined".into()];
                for (token, status) in &pair.results {
                    if let Some(s) = status {
                        cases.push(format!(
                            "{{ readonly status: {}; readonly outcome: {} }}",
                            quote(s),
                            quote(token)
                        ));
                    }
                }
                let result = cases.join(" | ");
                out.push_str(&format!("  [{name}]: (origin: string, operationId: string, signal?: AbortSignal) => callEndpoint<{result}>(origin, revision, \"GET\", {path}, idChars, operationId, undefined, signal, \"poll\"),\n"));
            } else {
                let params = fields(&w.input, None, &[], None);
                let identity = quote(&pair.identity);
                out.push_str(&format!("  [{name}]: (origin: string, input: {{ readonly {identity}: string; {params} }}, signal?: AbortSignal) => callEndpoint<{{ readonly operationId: string; readonly resultUrl: string }}>(origin, revision, \"POST\", {path}, idChars, undefined, input, signal, \"admit\"),\n"));
            }
        }
        if !found {
            return Err("no workflow admission endpoints".into());
        }
        out.push_str("});\n");
        Ok(out)
    }

    fn preview(&self) -> Check<Preview<'_>> {
        let mut command = None;
        let mut read = None;
        let mut create = None;
        for route in &self.routes {
            match &self.ops[route.operation].action {
                Action::Command(_)
                    if route.projection != Projection::Standard && command.is_none() =>
                {
                    command = Some(route)
                }
                Action::Query(q) if read.is_none() => {
                    read = Some((route.operation, q, route.path.as_str()))
                }
                Action::Create(_) if create.is_none() => create = Some(route.path.as_str()),
                _ => {
                    return Err(
                        "preview requires one decision and at most one read and create".into(),
                    );
                }
            }
        }
        let command = command.ok_or("preview requires a decision endpoint")?;
        if self.roots.len() != 1
            || self.ops.len() != self.routes.len()
            || self.durable
            || !self.lines.is_empty()
        {
            return Err("preview requires a single fully exposed entity module".into());
        }
        match command.projection {
            Projection::Row(i) if read.is_some_and(|(q, _, _)| i == q) && create.is_some() => (),
            Projection::Decision if create.is_none() => (),
            _ => return Err("projected preview requires the matching read and create".into()),
        }
        Ok(Preview {
            command,
            read: read.map(|(_, q, path)| (q, path)),
            create,
        })
    }

    #[cfg(any(test, not(feature = "host")))]
    pub(crate) fn into_preview(mut self) -> Check<Plan> {
        let index = self.preview()?.command.operation;
        let Action::Command(plan) = self.ops.swap_remove(index).action else {
            unreachable!("admitted preview")
        };
        Ok(*plan)
    }

    pub(super) fn requires_preview(&self) -> bool {
        self.routes
            .iter()
            .any(|r| r.projection != Projection::Standard)
    }

    /// Generate a pinned TypeScript client for the admitted HTTP surface.
    /// # Errors
    /// Rejects unsafe JavaScript integers and unsupported combinations of
    /// preview and general application endpoints.
    pub fn typescript(&self) -> Check<String> {
        #[cfg(feature = "host")]
        if self.receipts.is_some() {
            return Err("receipt HTTP clients are not supported yet".into());
        }
        if self.requires_preview() {
            let preview = self.preview()?;
            return self.root(0).decision_client(
                &self.revision,
                &preview.command.path,
                preview.read,
                preview.create,
            );
        }
        if self.routes.is_empty() {
            return Err("no HTTP endpoints".into());
        }
        let mut out = format!(
            "// Generated HTTP bindings. This catalog runs on the host.\nimport {{ callEndpoint }} from \"./runtime.js\";\nexport const revision = {};\nconst idChars = {};\nexport const app = Object.freeze({{\n",
            quote(&self.revision),
            quote(super::ID_CHARS)
        );
        #[cfg(feature = "host")]
        let mut workflow_inputs = String::new();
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
                #[cfg(feature = "host")]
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
                #[cfg(feature = "host")]
                Action::Workflow(program) => {
                    let refs = &program.refinements;
                    check_numbers(&program.input, &refs.command, None, "workflow")?;
                    if !refs.command.is_empty() {
                        workflow_inputs.push_str(&format!("  [{}]: {{\n", quote(&route.name)));
                        for (name, id) in &refs.command {
                            let spec = refs.find(id).expect("linked workflow refinement");
                            browser_scalar(spec)?;
                            workflow_inputs.push_str(&format!(
                                "    [{}]: {},\n",
                                quote(name),
                                serde_json::to_string(spec).unwrap()
                            ));
                        }
                        workflow_inputs.push_str("  },\n");
                    }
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
        out.push_str("});\n");
        #[cfg(feature = "host")]
        if !workflow_inputs.is_empty() {
            out.push_str(&format!(
                "export const workflowInputs = {{\n{workflow_inputs}}} as const;\n"
            ));
        }
        Ok(out)
    }
}
