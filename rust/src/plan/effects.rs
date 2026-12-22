//! Link versioned effect signatures and emit matching worker interfaces.
use super::{
    Catalog,
    application::{Action, Application},
    codec::{Shape, Target},
};
type Reply<'a> = Option<(&'a Target, &'a Shape, Option<&'a Shape>)>;
pub(super) type Call<'a> = (&'a Target, Reply<'a>);

impl Application {
    // Admission and handler generation share the same revision check.
    pub(super) fn effect_calls(&self) -> Check<BTreeMap<&Target, Reply<'_>>> {
        let mut calls = BTreeMap::new();
        for op in &self.ops {
            if let Action::Workflow(program) = &op.action {
                for (contract, shape) in program.external_contracts() {
                    if calls
                        .insert(contract, shape)
                        .is_some_and(|prev| prev != shape)
                    {
                        return Err(format!("inconsistent effect contract {}", contract.id));
                    }
                }
            }
        }
        Ok(calls)
    }

    fn named_events(&self) -> impl Iterator<Item = (&str, &Target, &Shape, &Catalog)> {
        self.ops
            .iter()
            .filter_map(|op| match &op.action {
                Action::Command(p) => Some(p),
                _ => None,
            })
            .flat_map(|p| {
                p.outputs
                    .as_ref()
                    .and_then(|o| o.events.as_ref())
                    .into_iter()
                    .flatten()
                    .map(move |(target, shape)| (p.operation.as_str(), target, shape, &p.enums))
            })
    }

    #[cfg(all(feature = "databases", unix))]
    pub(crate) fn event_bindings(&self) -> serde_json::Value {
        self.named_events().map(|(operation,t,_,_)| {
            serde_json::json!({"operation":operation,"id":t.id,"revision":t.revision})
        }).collect()
    }
}

use super::{Check, Kind, schedule::Schedule};
use std::{
    collections::{BTreeMap, BTreeSet},
    fmt::Write,
};

// Preserve the wire spelling in serde. Only disambiguate identifiers that collide.
fn ident(name: &str, used: &mut BTreeSet<String>) -> String {
    let mut safe = String::new();
    for c in name.chars() {
        if c.is_ascii_uppercase() && !safe.is_empty() && !safe.ends_with('_') {
            safe.push('_')
        }
        safe.push(if c.is_ascii_alphanumeric() {
            c.to_ascii_lowercase()
        } else {
            '_'
        });
    }
    let mut candidate = safe.clone();
    let mut n = 1;
    while !used.insert(candidate.clone()) {
        candidate = format!("{safe}_{n}");
        n += 1;
    }
    candidate
}

fn rust_shape(out: &mut String, name: &str, shape: &Shape, enums: &Catalog) {
    rust_record(out, name, shape, enums, "Deserialize")
}

fn rust_record(out: &mut String, name: &str, shape: &Shape, enums: &Catalog, derive: &str) {
    let mut fields = String::new();
    let mut used = BTreeSet::new();
    for (i, (field, kind)) in shape.0.iter().enumerate() {
        let nested = format!("{name}Field{i}");
        let ty = match kind {
            Kind::Text => "String".into(),
            Kind::Integer => "i64".into(),
            Kind::Flag => "bool".into(),
            Kind::Enum(id) => {
                writeln!(out, "#[derive(serde::Deserialize)] pub enum {nested} {{").unwrap();
                for (n, (_, wire)) in enums[id].cases.iter().enumerate() {
                    writeln!(out, "    #[serde(rename={wire:?})] Case{n},").unwrap();
                }
                out.push_str("}\n");
                nested
            }
            Kind::Object(s) | Kind::Optional(s) | Kind::Collection(s) => {
                rust_record(out, &nested, s, enums, derive);
                match kind {
                    Kind::Optional(_) => format!("Option<{nested}>"),
                    Kind::Collection(_) => format!("Vec<{nested}>"),
                    _ => nested,
                }
            }
        };
        writeln!(
            fields,
            "    #[serde(rename={field:?})] pub field_{}: {ty},",
            ident(field, &mut used)
        )
        .unwrap();
    }
    writeln!(out,"#[derive(serde::{derive})]\n#[serde(deny_unknown_fields)]\npub struct {name} {{\n{fields}}}").unwrap();
}

fn ts_shape(shape: &Shape, enums: &Catalog) -> String {
    let fields = shape
        .0
        .iter()
        .map(|(name, k)| {
            let ty = match k {
                Kind::Integer => "bigint".into(),
                Kind::Object(s) => ts_shape(s, enums),
                Kind::Collection(s) => format!("ReadonlyArray<{}>", ts_shape(s, enums)),
                Kind::Optional(s) => format!("{} | null", ts_shape(s, enums)),
                _ => super::typescript::field_type(k, Some(enums)),
            };
            format!("readonly {}: {ty}", serde_json::json!(name))
        })
        .collect::<Vec<_>>()
        .join("; ");
    format!("{{ {fields} }}")
}

fn ts_pin(t: &Target) -> String {
    format!(
        "{{ readonly id: {}; readonly revision: {}n }}",
        serde_json::json!(t.id),
        t.revision
    )
}

/// Generate revision-pinned worker interfaces from an admitted application or schedule.
/// # Errors
/// Rejects invalid artifacts, missing contracts and unsupported languages.
pub fn effect_types(bytes: &[u8], language: &str) -> Check<String> {
    let rust = match language {
        "rust" => true,
        "typescript" => false,
        _ => return Err("expected rust or typescript".into()),
    };
    let mut types = String::new();
    let mut methods = String::new();
    let mut arms = String::new();
    let revision;
    if let Ok(schedule) = Schedule::load(bytes) {
        revision = schedule.revision;
        let s = schedule.spec;
        if rust {
            rust_shape(&mut types, "RequestInput", &s.input, &Catalog::new());
            types.push_str("pub enum RequestResult { Accepted(String), Refused }\npub enum CleanupResult { Compensated, Rejected }\n");
            methods.push_str(r#"    async fn request(&self, key:&str, scope:&str, input:RequestInput) -> Result<RequestResult,String>;
    async fn publish(&self, key:&str, receipt:&str) -> Result<(),String>;
    async fn compensate(&self, key:&str, scope:&str, receipt:&str) -> Result<CleanupResult,String>;
"#);
            writeln!(arms,r#"        Effect::Request {{ contract:({:?},{}), receipt_schema:({:?},{}), input, scope }} => {{
            let input = serde_json::from_value(serde_json::Value::Object(input.clone())).map_err(|e|e.to_string())?;
            match handler.request(key,scope,input).await? {{
                RequestResult::Accepted(token) if !token.is_empty()=>EffectResult::Accepted(token),
                RequestResult::Accepted(_)=>return Err("empty receipt".into()),
                RequestResult::Refused=>EffectResult::Refused,
            }}
        }}
        Effect::Publish {{ contract:({:?},{}), receipt }} => {{
            handler.publish(key,receipt).await?;
            EffectResult::Published
        }}
        Effect::Compensate {{ process:({:?},{}),contract:({:?},{}),scope,receipt }} => {{
            match handler.compensate(key,scope,receipt).await? {{
                CleanupResult::Compensated=>EffectResult::Compensated,
                CleanupResult::Rejected=>EffectResult::CompensationRejected,
            }}
        }}"#,s.request.id,s.request.revision,s.receipt.id,s.receipt.revision,s.event.id,s.event.revision,s.cleanup.process.id,s.cleanup.process.revision,s.cleanup.contract.id,s.cleanup.contract.revision).unwrap();
        } else {
            writeln!(methods,r#"  request(work: {{ readonly key:string; readonly scope:string; readonly request:{}; readonly receiptSchema:{}; readonly input:{} }}): Promise<{{ accepted:string }} | "refused">;
  publish(work: {{ readonly key:string; readonly event:{}; readonly receipt:string }}): Promise<"published">;
  compensate(work: {{ readonly key:string; readonly scope:string; readonly child:{}; readonly contract:{}; readonly receipt:string }}): Promise<"compensated" | "compensationRejected">;"#,ts_pin(&s.request),ts_pin(&s.receipt),ts_shape(&s.input,&Catalog::new()),ts_pin(&s.event),ts_pin(&s.cleanup.process),ts_pin(&s.cleanup.contract)).unwrap();
        }
    } else {
        let admitted = Application::load(bytes);
        #[cfg(feature = "databases")]
        let admitted = admitted.or_else(|e| {
            crate::PostgresDeployment::load(bytes)
                .map(crate::PostgresDeployment::into_application)
                .map_err(|_| e)
        });
        let app = admitted?;
        revision = app.revision.clone();
        let events: BTreeMap<_, _> = app
            .named_events()
            .map(|(_, t, s, e)| (&t.id, (t.revision, s, e)))
            .collect();
        let calls = app.effect_calls()?;
        if events.is_empty() && calls.is_empty() {
            return Err("no named effects".into());
        }
        let mut used = BTreeSet::new();
        if rust
            && calls
                .values()
                .any(|entry| matches!(entry, Some((_, _, None))))
        {
            types.push_str("pub enum RequestResult { Accepted(String), Refused }\n");
        }
        for (i, (target, request)) in calls.into_iter().enumerate() {
            let (id, revision) = (&target.id, target.revision);
            let name = ident(id, &mut used);
            match request {
                Some((schema,input,Some(reply))) if rust=>{
                    rust_shape(&mut types,&format!("RequestInput{i}"),input,&Catalog::new());
                    rust_record(&mut types,&format!("Reply{i}"),reply,&Catalog::new(),"Serialize");
                    writeln!(types,"pub enum Decision{i} {{ Accepted(String, Reply{i}), Refused }}").unwrap();
                    writeln!(methods,"    async fn request_{name}(&self,key:&str,scope:&str,input:RequestInput{i}) -> Result<Decision{i},String>;").unwrap();
                    writeln!(arms,r#"        Effect::Request {{ contract:({id:?},{revision}), receipt_schema:({:?},{}), input, scope }} => {{
            let input=serde_json::from_value(serde_json::Value::Object(input.clone())).map_err(|e|e.to_string())?;
            match handler.request_{name}(key,scope,input).await? {{
                Decision{i}::Accepted(receipt,reply)=>EffectResult::Replied{{receipt,value:serde_json::to_value(reply).map_err(|e|e.to_string())?}},
                Decision{i}::Refused=>EffectResult::Refused,
            }}
        }}"#,schema.id,schema.revision).unwrap();
                }
                Some((schema,input,None)) if rust=>{
                    rust_shape(&mut types,&format!("RequestInput{i}"),input,&Catalog::new());
                    writeln!(methods,"    async fn request_{name}(&self,key:&str,scope:&str,input:RequestInput{i}) -> Result<RequestResult,String>;").unwrap();
                    writeln!(arms,r#"        Effect::Request {{ contract:({id:?},{revision}), receipt_schema:({:?},{}), input, scope }} => {{
            let input=serde_json::from_value(serde_json::Value::Object(input.clone())).map_err(|e|e.to_string())?;
            match handler.request_{name}(key,scope,input).await? {{
                RequestResult::Accepted(token) if !token.is_empty()=>EffectResult::Accepted(token),
                RequestResult::Accepted(_)=>return Err("empty receipt".into()),
                RequestResult::Refused=>EffectResult::Refused,
            }}
        }}"#,schema.id,schema.revision).unwrap();
                }
                None if rust=>{
                    writeln!(methods,"    async fn publish_{name}(&self,key:&str,receipt:&str) -> Result<(),String>;").unwrap();
                    writeln!(arms,r#"        Effect::Publish {{ contract:({id:?},{revision}),receipt }} => {{
            handler.publish_{name}(key,receipt).await?;
            EffectResult::Published
        }}"#).unwrap();
                }
                Some((schema,input,Some(reply)))=>writeln!(methods,r#"  request_{name}(work: {{ readonly key:string; readonly scope:string; readonly request:{}; readonly receiptSchema:{}; readonly input:{} }}): Promise<{{ replied: {{ receipt:string; value:{} }} }} | "refused">;"#,ts_pin(target),ts_pin(schema),ts_shape(input,&Catalog::new()),ts_shape(reply,&Catalog::new())).unwrap(),
                Some((schema,input,None))=>writeln!(methods,r#"  request_{name}(work: {{ readonly key:string; readonly scope:string; readonly request:{}; readonly receiptSchema:{}; readonly input:{} }}): Promise<{{ accepted:string }} | "refused">;"#,ts_pin(target),ts_pin(schema),ts_shape(input,&Catalog::new())).unwrap(),
                None=>writeln!(methods,r#"  publish_{name}(work: {{ readonly key:string; readonly event:{}; readonly receipt:string }}): Promise<"published">;"#,ts_pin(target)).unwrap(),
            }
        }
        for (i, (id, (rev, shape, enums))) in events.into_iter().enumerate() {
            if rust {
                let method = format!("emit_{}", ident(id, &mut used));
                rust_shape(&mut types, &format!("Event{i}"), shape, enums);
                writeln!(
                    methods,
                    "    async fn {method}(&self,key:&str,payload:Event{i}) -> Result<(),String>;"
                )
                .unwrap();
                writeln!(arms,r#"        Effect::EmitEvent {{ contract:({id:?},{rev}),payload }} => {{
            handler.{method}(key,serde_json::from_value(payload.clone()).map_err(|e|e.to_string())?).await?;
            EffectResult::Published
        }}"#).unwrap();
            } else {
                let name = serde_json::json!(id);
                writeln!(methods,"  {name}(work: {{ readonly key:string; readonly event:{{ readonly type:{name}; readonly revision:{rev}n; readonly payload:{} }} }}): Promise<\"published\">;",ts_shape(shape,enums)).unwrap();
            }
        }
    }
    if !rust {
        return Ok(format!(
            "// Decode all JSON integers losslessly as bigint.\nexport const revision = {revision:?} as const;\nexport interface EffectHandler {{\n{methods}}}\n"
        ));
    }
    Ok(format!(
        r#"use cohesive_host::{{Effect,EffectLease,EffectResult}};
pub const REVISION:&str = {revision:?};
{types}
#[allow(async_fn_in_trait)]
pub trait EffectHandler {{
{methods}}}
pub async fn dispatch(handler:&impl EffectHandler,lease:&EffectLease)->Result<EffectResult,String>{{
    if lease.revision()!=REVISION {{return Err("wrong artifact revision".into())}}
    let key=lease.key();
    Ok(match lease.effect(){{
{arms}        _=>return Err("unexpected effect contract".into()),
    }})
}}
"#
    ))
}
