use super::*;

fn sample() -> Value {
    // Compiler fixture for the fingerprint pass, before operation linking.
    json!({
        "requires":["atomic-entity","enums","http","transitions","workflows"],
        "model":{
            "application":{"id":"λ","revision":1},
            "endpoints":[{"http":[]}],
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
        "COHESIVE".repeat(LIMIT / 8 + 1),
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
