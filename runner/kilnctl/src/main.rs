// SPDX-License-Identifier: MIT
//! The program `kilnctl`: its version, then the command line (lib.rs). Only this file is compiled for a new version
//! number, so nothing else belongs here.
fn main() -> std::process::ExitCode {
    kiln_manage::buildinfo::set(kiln_stamp::version!());
    kilnctl_lib::main()
}
