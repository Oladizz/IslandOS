#![cfg_attr(not(test), deny(clippy::unwrap_used, clippy::expect_used))]

pub mod ffi;
pub mod recorder_core;
pub mod recorder_dsp;
pub mod recorder_lifecycle;
pub mod tinyasr_bridge;

#[cfg(target_os = "windows")]
pub mod recorder;
