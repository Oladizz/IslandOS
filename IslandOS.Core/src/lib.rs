#![cfg_attr(not(test), deny(clippy::unwrap_used, clippy::expect_used))]

pub mod ffi;
pub mod ocr;
pub mod nlp_tasks;
pub mod recorder_dsp;
pub mod recorder_lifecycle;
pub mod tinyasr_bridge;

#[cfg(target_os = "windows")]
mod clipboard;
#[cfg(target_os = "windows")]
mod hooks;
#[cfg(target_os = "windows")]
mod audio;
#[cfg(target_os = "windows")]
mod database;
#[cfg(target_os = "windows")]
mod shelf;
#[cfg(target_os = "windows")]
mod activity;
#[cfg(target_os = "windows")]
pub mod recorder;
