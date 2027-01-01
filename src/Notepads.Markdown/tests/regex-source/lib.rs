// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE file in the project root for license information.
// ---------------------------------------------------------------------------------------------

//! Exercise the actual vendored adapter source, including its private weak
//! index and controlled matching regressions. The published syntect archive
//! omits upstream parser/HTML testdata, so its whole-crate unit target cannot
//! be compiled directly. Production parser coverage remains in markdown-core.

#[path = "../../vendor/syntect/src/parsing/execution.rs"]
pub mod execution;
#[path = "../../vendor/syntect/src/parsing/regex.rs"]
pub mod regex;
