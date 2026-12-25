//! Public command syntax, exit status and separation of diagnostics from output.
#![cfg(feature = "cli")]

use std::process::Command;

const SDK: &str = env!("CARGO_BIN_EXE_cohesive");
const RUNTIME: &str = env!("CARGO_BIN_EXE_cohesive-runtime");

fn help(bin: &str, args: &[&str]) -> String {
    let output = Command::new(bin).args(args).arg("--help").output().unwrap();
    assert!(
        output.status.success(),
        "{args:?}: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert!(output.stderr.is_empty());
    String::from_utf8(output.stdout).unwrap()
}

fn invalid(bin: &str, args: &[&str]) {
    let output = Command::new(bin).args(args).output().unwrap();
    assert_eq!(
        output.status.code(),
        Some(2),
        "{args:?}: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert!(output.stdout.is_empty());
    assert!(String::from_utf8_lossy(&output.stderr).contains("error:"));
}

#[test]
fn help_reflects_the_binary_without_loading_artifacts() {
    for bin in [SDK, RUNTIME] {
        let commands = help(bin, &[]);
        assert_eq!(
            commands.contains("recommend-indexes"),
            cfg!(feature = "databases")
        );
        assert_eq!(
            commands.contains("participant"),
            cfg!(feature = "databases")
        );
    }
    for (bin, cmd) in [(SDK, "dev"), (RUNTIME, "run"), (RUNTIME, "stdio")] {
        let usage = help(bin, &[cmd]);
        assert_eq!(usage.contains("PINS"), cfg!(feature = "databases"));
    }
    let build = help(SDK, &["build"]);
    assert!(build.contains("--framed") && build.contains("--browser"));
    assert!(help(RUNTIME, &["computation", "missing"]).contains("timeline"));
    assert_eq!(
        help(RUNTIME, &["migration", "missing"]).contains("resume"),
        cfg!(feature = "mongodb")
    );
}

#[test]
fn errors_precede_file_access_and_keep_stdout_clean() {
    invalid(SDK, &["build", "--framed", "--framed"]);
    invalid(SDK, &["effect-types", "java", "missing"]);
    invalid(SDK, &["dev", "missing", "placement"]);
    invalid(RUNTIME, &["stdio", "missing", "placement"]);
    invalid(RUNTIME, &["run", "missing", "placement", "pins", "extra"]);
    invalid(RUNTIME, &["computation", "missing", "unknown"]);
}

#[cfg(feature = "databases")]
#[test]
fn deployment_commands_are_shared_and_guard_setup() {
    for bin in [SDK, RUNTIME] {
        let output = Command::new(bin)
            .args(["seed", "missing", "data"])
            .env_remove("COHESIVE_SETUP")
            .output()
            .unwrap();
        assert_eq!(output.status.code(), Some(1));
        assert!(String::from_utf8_lossy(&output.stderr).contains("requires COHESIVE_SETUP=1"));
        invalid(bin, &["watermark", "missing", "stream", "abc"]);
    }
    invalid(RUNTIME, &["participant", "missing", "follow", "id", "0"]);
    invalid(
        RUNTIME,
        &["protocol", "missing", "listen", "id", "role", "65536"],
    );
    invalid(SDK, &["subscription", "entry", "file", "--placement", ""]);
}
