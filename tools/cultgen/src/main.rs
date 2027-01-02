use std::path::PathBuf;
use std::process::ExitCode;

use cultgen::emit::cs::emit_cs;
use cultgen::emit::parity::emit_parity;
use cultgen::emit::rs::emit_rs;
use cultgen::emit::ts::emit_ts;
use cultgen::emit::{EmitConfig, check_generated_dir, write_generated_dir};
use cultgen::load_and_normalize;
use cultgen::lock::{check_and_update_lock, initial_lock, read_lock_file, write_lock_file};

fn print_usage() {
    eprintln!(
        "usage:\n  \
         cultgen ir <schema.ron>\n  \
         cultgen lock <schema.ron> --lock <file.lock> [--update]\n  \
         cultgen emit <schema.ron> --lock <file.lock> [--rs <dir>] [--cs <dir>] [--ts <dir>] [--parity <dir>] [--ts-cultcache-import <spec>]\n  \
         cultgen check <schema.ron> --lock <file.lock> [--rs <dir>] [--cs <dir>] [--ts <dir>] [--parity <dir>] [--ts-cultcache-import <spec>]"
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

struct EmitArgs {
    schema: PathBuf,
    lock_path: PathBuf,
    rs_dir: Option<PathBuf>,
    cs_dir: Option<PathBuf>,
    ts_dir: Option<PathBuf>,
    parity_dir: Option<PathBuf>,
    ts_cultcache_import: String,
}

fn parse_emit_args(args: &[String]) -> Result<EmitArgs, String> {
    let mut schema: Option<PathBuf> = None;
    let mut lock_path: Option<PathBuf> = None;
    let mut rs_dir: Option<PathBuf> = None;
    let mut cs_dir: Option<PathBuf> = None;
    let mut ts_dir: Option<PathBuf> = None;
    let mut parity_dir: Option<PathBuf> = None;
    let mut ts_cultcache_import: Option<String> = None;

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
            "--rs" => {
                i += 1;
                let Some(val) = args.get(i) else {
                    return Err("--rs requires a directory path".to_string());
                };
                if rs_dir.is_some() {
                    return Err("--rs specified multiple times".to_string());
                }
                rs_dir = Some(PathBuf::from(val));
            }
            "--cs" => {
                i += 1;
                let Some(val) = args.get(i) else {
                    return Err("--cs requires a directory path".to_string());
                };
                if cs_dir.is_some() {
                    return Err("--cs specified multiple times".to_string());
                }
                cs_dir = Some(PathBuf::from(val));
            }
            "--ts" => {
                i += 1;
                let Some(val) = args.get(i) else {
                    return Err("--ts requires a directory path".to_string());
                };
                if ts_dir.is_some() {
                    return Err("--ts specified multiple times".to_string());
                }
                ts_dir = Some(PathBuf::from(val));
            }
            "--parity" => {
                i += 1;
                let Some(val) = args.get(i) else {
                    return Err("--parity requires a directory path".to_string());
                };
                if parity_dir.is_some() {
                    return Err("--parity specified multiple times".to_string());
                }
                parity_dir = Some(PathBuf::from(val));
            }
            "--ts-cultcache-import" => {
                i += 1;
                let Some(val) = args.get(i) else {
                    return Err("--ts-cultcache-import requires an import specifier".to_string());
                };
                if ts_cultcache_import.is_some() {
                    return Err("--ts-cultcache-import specified multiple times".to_string());
                }
                ts_cultcache_import = Some(val.clone());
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
    Ok(EmitArgs {
        schema,
        lock_path,
        rs_dir,
        cs_dir,
        ts_dir,
        parity_dir,
        ts_cultcache_import: ts_cultcache_import
            .unwrap_or_else(|| "@gamecult/cultcache-ts".to_string()),
    })
}

fn report_diagnostics(diags: &[cultgen::ir::Diagnostic]) {
    for diag in diags {
        eprintln!("{diag}");
    }
}

fn validate_schema_and_lock(
    schema_path: &PathBuf,
    lock_path: &PathBuf,
) -> Result<cultgen::ir::NormalizedIr, i32> {
    let ir = load_and_normalize(schema_path).map_err(|diags| {
        report_diagnostics(&diags);
        1
    })?;
    if !lock_path.exists() {
        eprintln!("lockfile {} does not exist", lock_path.display());
        return Err(1);
    }
    let prev = read_lock_file(lock_path).map_err(|err| {
        eprintln!("{err}");
        1
    })?;
    let next = check_and_update_lock(&ir, &prev).map_err(|diags| {
        report_diagnostics(&diags);
        1
    })?;
    if next != prev {
        eprintln!(
            "lockfile {} has unrecorded schema drift; run `cultgen lock {} --lock {} --update`",
            lock_path.display(),
            schema_path.display(),
            lock_path.display()
        );
        return Err(1);
    }
    Ok(ir)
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
                } else if next != prev {
                    eprintln!(
                        "lockfile {} has unrecorded schema drift; run `cultgen lock {} --lock {} --update`",
                        lock_path.display(),
                        schema_path.display(),
                        lock_path.display()
                    );
                    return Err(1);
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
        "emit" => {
            let opts = parse_emit_args(&args[1..]).map_err(|msg| {
                eprintln!("error: {msg}");
                print_usage();
                2
            })?;
            let ir = validate_schema_and_lock(&opts.schema, &opts.lock_path)?;
            let emit_cfg = EmitConfig {
                ts_cultcache_import: opts.ts_cultcache_import,
            };
            if let Some(dir) = &opts.rs_dir {
                let files = emit_rs(&ir);
                write_generated_dir(dir, &files).map_err(|err| {
                    eprintln!("{err}");
                    1
                })?;
            }
            if let Some(dir) = &opts.cs_dir {
                let files = emit_cs(&ir);
                write_generated_dir(dir, &files).map_err(|err| {
                    eprintln!("{err}");
                    1
                })?;
            }
            if let Some(dir) = &opts.ts_dir {
                let files = emit_ts(&ir, &emit_cfg);
                write_generated_dir(dir, &files).map_err(|err| {
                    eprintln!("{err}");
                    1
                })?;
            }
            if let Some(dir) = &opts.parity_dir {
                let files = emit_parity(&ir);
                write_generated_dir(dir, &files).map_err(|err| {
                    eprintln!("{err}");
                    1
                })?;
            }
            Ok(())
        }
        "check" => {
            let opts = parse_emit_args(&args[1..]).map_err(|msg| {
                eprintln!("error: {msg}");
                print_usage();
                2
            })?;
            let ir = validate_schema_and_lock(&opts.schema, &opts.lock_path)?;
            let emit_cfg = EmitConfig {
                ts_cultcache_import: opts.ts_cultcache_import,
            };
            let mut all_errors = Vec::new();
            if let Some(dir) = &opts.rs_dir {
                let files = emit_rs(&ir);
                if let Err(mut errs) = check_generated_dir(dir, &files, "rust") {
                    all_errors.append(&mut errs);
                }
            }
            if let Some(dir) = &opts.cs_dir {
                let files = emit_cs(&ir);
                if let Err(mut errs) = check_generated_dir(dir, &files, "csharp") {
                    all_errors.append(&mut errs);
                }
            }
            if let Some(dir) = &opts.ts_dir {
                let files = emit_ts(&ir, &emit_cfg);
                if let Err(mut errs) = check_generated_dir(dir, &files, "typescript") {
                    all_errors.append(&mut errs);
                }
            }
            if let Some(dir) = &opts.parity_dir {
                let files = emit_parity(&ir);
                if let Err(mut errs) = check_generated_dir(dir, &files, "parity") {
                    all_errors.append(&mut errs);
                }
            }
            if !all_errors.is_empty() {
                for err in all_errors {
                    eprintln!("{err}");
                }
                return Err(1);
            }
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
