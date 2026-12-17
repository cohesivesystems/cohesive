use super::*;

fn sample() -> Value {
    // Compiler fixture for the fingerprint pass, before operation linking.
    json!({
        "requires":["atomic-entity","enums","http","transitions","workflows"],
        "model":{
            "application":{"id":"λ","revision":1},
            "endpoints":[{"http":["run","/run",{"id":"run","revision":1},[]]}],
            "queries":[],
            "entities":[{
                "state":{"entity":"Sample","repository":"atomicEntity","seeds":[["id",{"source":i64::MIN}]]},
                "queries":[],"creates":[],
                "transitions":[{"operation":"run","revision":1,"source":"file:1","verification":"z3-unsat","guards":[1,2]}]
            }],
            "workflows":[[{"id":"ship","revision":1},{"source":"file:2","outcomes":["ok"],"entry":{"return":"ok"},"continuations":[]}]]
        },
        "results":[[{"id":"ship","revision":1},{"id":"status","revision":1,"cases":[["Accepted","ok"]]}]]
    })
}

fn semantic(payload: &Value) -> String {
    describe(&payload.to_string(), Profile::Indexed)
        .unwrap()
        .0
        .semantic_sha256
}

#[test]
fn semantic_changes_distinguish_ids_tokens_order_and_data_named_source() {
    let mut p = sample();
    let original = semantic(&p);
    p["model"]["workflows"][0][1]["source"] = json!("moved:17");
    p["model"]["entities"][0]["transitions"][0]["verification"] = json!("pending");
    assert_eq!(semantic(&p), original);
    for (path, replacement) in [
        ("/results/0/1/revision", json!(2)),
        ("/results/0/1/cases/0/0", json!("Other")),
        ("/model/entities/0/state/seeds/0/1/source", json!(i64::MAX)),
        ("/model/entities/0/transitions/0/guards", json!([2, 1])),
    ] {
        let mut other = p.clone();
        *other.pointer_mut(path).unwrap() = replacement;
        assert_ne!(semantic(&other), original, "{path}");
    }
    p["results"][0][1]["cases"][0][1] = json!("different");
    assert!(
        package_application(&p.to_string())
            .unwrap_err()
            .contains("result mismatch")
    );
}

#[test]
fn transaction_isolation_requires_capability_and_changes_semantic_identity() {
    let mut p = sample();
    let original = semantic(&p);
    p["model"]["workflows"][0][1]["atomicIsolation"] = json!("snapshot");
    assert!(
        package_application(&p.to_string())
            .unwrap_err()
            .contains("capability mismatch")
    );
    p["requires"]
        .as_array_mut()
        .unwrap()
        .insert(1, json!("atomic-workflows"));
    let snapshot = semantic(&p);
    assert_ne!(original, snapshot);
    p["model"]["workflows"][0][1]["atomicIsolation"] = json!("serializable");
    assert_ne!(snapshot, semantic(&p));
    p["model"]["workflows"][0][1]["atomicIsolation"] = Value::Null;
    assert!(package_application(&p.to_string()).is_err());
}

#[test]
fn lexical_scope_capabilities_follow_control_edges_only() {
    let mut p = sample();
    let entry = &mut p["model"]["workflows"][0][1]["entry"];
    *entry = json!({"choice":[{"lit":true},{"return":"ok"},
        {"atomic":["snapshot","advance",{"return":"ok"}]}]});
    assert!(
        package_application(&p.to_string())
            .unwrap_err()
            .contains("capability mismatch")
    );
    p["requires"]
        .as_array_mut()
        .unwrap()
        .insert(1, json!("atomic-workflows"));
    let before = semantic(&p);
    p["model"]["workflows"][0][1]["entry"]["choice"][2]["atomic"][0] = json!("serializable");
    assert_ne!(before, semantic(&p));
    let mut tags = BTreeSet::new();
    workflow_requirements(
        &json!({"choice":[{"lit":{"atomic":1,"saga":1}},{"return":"ok"},{"fail":"ok"}]}),
        &mut tags,
    );
    assert!(tags.is_empty());
    workflow_requirements(
        &json!({"choice":[{"lit":true},{"return":"ok"},{"saga":[]}]}),
        &mut tags,
    );
    assert_eq!(
        tags,
        BTreeSet::from([Capability::AtomicWorkflows, Capability::SagaCompensation])
    );
}

#[test]
fn cardinality_capability_follows_handlers_but_not_literals_or_simple_returns() {
    let mut tags = BTreeSet::new();
    let mut entry = json!({"fetch":["rows",{},{"matchOne":"literal"},
        {"one":["rows","empty","many",{"return":"ok"}]}]});
    workflow_requirements(&entry, &mut tags);
    assert!(tags.is_empty());
    entry["fetch"][3] =
        json!({"matchOne":["rows",{"fail":"empty"},{"return":"many"},{"return":"ok"}]});
    workflow_requirements(&entry, &mut tags);
    assert_eq!(tags, BTreeSet::from([Capability::CardinalityHandlers]));
}

#[test]
fn durable_workflows_require_an_exact_manifest_and_change_the_semantic_pin() {
    let mut p = sample();
    let original = semantic(&p);
    p["model"]["workflows"][0][1]["durability"] = json!("required");
    assert!(
        package_application(&p.to_string())
            .unwrap_err()
            .contains("capability mismatch")
    );
    p["requires"]
        .as_array_mut()
        .unwrap()
        .insert(1, json!("durable-workflows"));
    assert_ne!(semantic(&p), original);
    for bad in [
        Value::Null,
        json!("optional"),
        json!({"required":null}),
        json!("unknown"),
    ] {
        p["model"]["workflows"][0][1]["durability"] = bad;
        assert!(
            package_application(&p.to_string())
                .unwrap_err()
                .contains("invalid workflow durability")
        );
    }
}

#[test]
fn frame_rejects_header_payload_and_capability_drift() {
    let payload = sample().to_string();
    let frame = package_application(&payload).unwrap();
    assert!(decode(frame.as_bytes()).is_ok());
    for bad in [
        frame.replacen("/1 ", "/2 ", 1),
        frame.replacen("json", "cbor", 1),
        frame.replacen("λ", "μ", 1),
        frame.replacen("application/1", "application/2", 1),
        frame.replacen("http", "grpc", 1),
        frame.replace("file:1", "file:3"),
        frame[..frame.len() - 1].to_string(),
        format!("{frame} "),
        "COHESIVE".repeat(FRAME_LIMIT / 8 + 1),
    ] {
        assert!(decode(bad.as_bytes()).is_err());
    }
    for bad in [
        payload.replace("http", "grpc"),
        payload.replace("\"enums\",", ""),
        payload.replace("\"http\",", "\"http\",\"http\","),
        payload.replace("\"source\":\"file:1\"", r#""source":"a","\u0073ource":"b""#),
        payload.replace(&i64::MIN.to_string(), "1.5"),
        payload.replace(&i64::MIN.to_string(), "18446744073709551616"),
        payload.replace(
            &i64::MIN.to_string(),
            &format!("{}0{}", "[".repeat(130), "]".repeat(130)),
        ),
    ] {
        assert!(package_application(&bad).is_err(), "accepted {bad}");
    }
}

#[test]
fn digest_envelope_borrows_exact_bytes_and_rejects_ambiguous_inputs() {
    let model = r#"{ "x" : "\u03bb", "n": -9223372036854775808 }"#;
    let bytes = crate::package(model).unwrap();
    let opened = Artifact::decode(bytes.as_bytes()).unwrap();
    assert_eq!(opened.model.get(), model);
    assert_eq!(opened.sha256, fingerprint(model));
    assert_eq!(
        opened.model.get().as_ptr(),
        bytes[bytes.find(model).unwrap()..].as_ptr()
    );
    assert_eq!(serde_json::to_string(&opened).unwrap(), bytes);
    for invalid in ["", "{", " {}", "{}\n", "{} {}"] {
        assert!(crate::package(invalid).is_err());
    }
    for invalid in [
        bytes.replace(r#"\u03bb"#, "λ"),
        bytes.replacen('{', r#"{"extra":0,"#, 1),
        bytes.replacen('{', r#"{"model":null,"#, 1),
        bytes.replacen('{', r#"{"sha256":"","#, 1),
    ] {
        assert!(Artifact::decode(invalid.as_bytes()).is_err());
    }
}

#[test]
fn manifest_round_trip_does_not_relax_canonical_header_admission() {
    let payload = sample().to_string();
    for profile in [Profile::Original, Profile::Indexed] {
        let (manifest, _, _) = describe(&payload, profile).unwrap();
        let text = serde_json::to_string(&manifest).unwrap();
        let restored: Manifest = serde_json::from_str(&text).unwrap();
        assert_eq!(restored, manifest);
        let frame = header(&manifest, payload.len()).unwrap() + &payload;
        assert!(decode(frame.as_bytes()).is_ok());
        for invalid in [
            frame.replacen("json ", "json 0", 1),
            frame.replacen(&text, &format!(" {text}"), 1),
            frame.replacen('{', r#"{"extra":1,"#, 1),
            frame.replacen('{', r#"{"language":"application/1","#, 1),
            frame.replacen('{', r#"{"definitions":null,"#, 1),
            frame.replacen(r#""http""#, r#""decision""#, 1),
        ] {
            assert!(decode(invalid.as_bytes()).is_err(), "accepted {invalid}");
        }
    }
}

#[test]
fn capabilities_are_string_tokens_and_demands_are_recomputed() {
    let payload = sample().to_string();
    for invalid in [r#"{"http":null}"#, r#""grpc""#, "null", "0"] {
        assert!(serde_json::from_str::<Capability>(invalid).is_err());
        assert!(package_application(&payload.replacen(r#""http""#, invalid, 1)).is_err());
    }
    for invalid in [
        payload.replace(r#""http","transitions""#, r#""transitions","http""#),
        payload.replace(r#""enums","http""#, r#""decision","enums","http""#),
        payload.replace(r#""atomic-entity""#, r#""durable-atomic-entity""#),
    ] {
        assert!(
            package_application(&invalid)
                .unwrap_err()
                .contains("capability mismatch")
        );
    }
    let mut typed = sample();
    typed["model"]["endpoints"][0] = json!({"other":[]});
    assert!(
        package_application(&typed.to_string())
            .unwrap_err()
            .contains("endpoint")
    );
}
