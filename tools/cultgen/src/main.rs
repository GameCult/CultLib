use std::path::PathBuf;
use std::process::ExitCode;

use cultgen::load_and_normalize;
use cultgen::lock::{check_and_update_lock, initial_lock, read_lock_file, write_lock_file};

fn print_usage() {
    eprintln!(
        "usage:\n  cultgen ir <schema.ron>\n  cultgen lock <schema.ron> --lock <file.lock> [--update]\n  cultgen check <schema.ron> --lock <file.lock>"
    );
}

fn parse_lock_args(args: &[String], allow_update: bool) -> Result<(PathBuf, PathBuf, bool), String> {
    let mut schema: Option<PathBuf> = None;
    let mut lock_path: Option<PathBuf> = None;
    let mut update = false;

    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--lock" => {
                i += 1;
                let Some(val) = args.get(i) else {
                    return Err("--lock requires a file path".to_string());
                };
                if lock_path.is_some() {
                    return Err("--lock specified multiple times".to_string());
                }
                lock_path = Some(PathBuf::from(val));
            }
            "--update" if allow_update => {
                update = true;
            }
            flag if flag.starts_with('-') => {
                return Err(format!("unknown flag `{flag}`"));
            }
            positional => {
                if schema.is_some() {
                    return Err(format!("unexpected positional argument `{positional}`"));
                }
                schema = Some(PathBuf::from(positional));
            }
        }
        i += 1;
    }

    let schema = schema.ok_or_else(|| "missing <schema.ron> argument".to_string())?;
    let lock_path = lock_path.ok_or_else(|| "missing --lock <file.lock> argument".to_string())?;
    Ok((schema, lock_path, update))
}

fn report_diagnostics(diags: &[cultgen::ir::Diagnostic]) {
    for diag in diags {
        eprintln!("{diag}");
    }
}

fn run() -> Result<(), i32> {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let Some(cmd) = args.first().map(String::as_str) else {
        print_usage();
        return Err(2);
    };

    match cmd {
        "ir" => {
            if args.len() != 2 || args[1].starts_with('-') {
                print_usage();
                return Err(2);
            }
            let schema_path = PathBuf::from(&args[1]);
            let ir = load_and_normalize(&schema_path).map_err(|diags| {
                report_diagnostics(&diags);
                1
            })?;
            let json = serde_json::to_string_pretty(&ir).map_err(|err| {
                eprintln!("ir: failed to serialize normalized IR: {err}");
                1
            })?;
            println!("{json}");
            Ok(())
        }
        "lock" => {
            let (schema_path, lock_path, update) =
                parse_lock_args(&args[1..], true).map_err(|msg| {
                    eprintln!("error: {msg}");
                    print_usage();
                    2
                })?;
            let ir = load_and_normalize(&schema_path).map_err(|diags| {
                report_diagnostics(&diags);
                1
            })?;
            if lock_path.exists() {
                let prev = read_lock_file(&lock_path).map_err(|err| {
                    eprintln!("{err}");
                    1
                })?;
                let next = check_and_update_lock(&ir, &prev).map_err(|diags| {
                    report_diagnostics(&diags);
                    1
                })?;
                if update {
                    write_lock_file(&lock_path, &next).map_err(|err| {
                        eprintln!("{err}");
                        1
                    })?;
                }
            } else if update {
                let next = initial_lock(&ir);
                write_lock_file(&lock_path, &next).map_err(|err| {
                    eprintln!("{err}");
                    1
                })?;
            } else {
                eprintln!(
                    "lockfile {} does not exist (pass --update to create it)",
                    lock_path.display()
                );
                return Err(1);
            }
            Ok(())
        }
        "check" => {
            let (schema_path, lock_path, _) =
                parse_lock_args(&args[1..], false).map_err(|msg| {
                    eprintln!("error: {msg}");
                    print_usage();
                    2
                })?;
            let ir = load_and_normalize(&schema_path).map_err(|diags| {
                report_diagnostics(&diags);
                1
            })?;
            if !lock_path.exists() {
                eprintln!("lockfile {} does not exist", lock_path.display());
                return Err(1);
            }
            let prev = read_lock_file(&lock_path).map_err(|err| {
                eprintln!("{err}");
                1
            })?;
            check_and_update_lock(&ir, &prev).map_err(|diags| {
                report_diagnostics(&diags);
                1
            })?;
            Ok(())
        }
        "-h" | "--help" | "help" => {
            print_usage();
            Ok(())
        }
        other => {
            eprintln!("unknown subcommand `{other}`");
            print_usage();
            Err(2)
        }
    }
}

fn main() -> ExitCode {
    match run() {
        Ok(()) => ExitCode::SUCCESS,
        Err(code) => ExitCode::from(code as u8),
    }
}
