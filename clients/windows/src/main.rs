fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    // Local diagnostics: they print to this terminal only and send nothing.
    match args.first().map(String::as_str) {
        Some("windows") => std::process::exit(freefall_windows::diag::windows()),
        Some("elements") => std::process::exit(freefall_windows::diag::elements(&args[1..])),
        #[cfg(windows)]
        Some("fixture-snapshot") => std::process::exit(freefall_windows::native_synthetic::dispatch(&args[1..])),
        #[cfg(windows)]
        Some("fixture-elements") => std::process::exit(freefall_windows::native_synthetic::dispatch_elements(&args[1..])),
        _ => {}
    }
    std::process::exit(freefall_client_core::runner::main(
        freefall_windows::CLIENT_NAME,
        freefall_windows::real_backends,
    ));
}
