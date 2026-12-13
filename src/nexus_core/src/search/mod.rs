//! Search: the instant file-name index (`name_index`) and search inside files (`content`).

pub mod activity;
pub mod carve;
pub mod catalog;
pub mod content;
pub mod extract;
pub mod fat;
#[cfg(test)]
mod fuzz_readers;
pub mod kinds;
pub mod mail;
pub mod media;
pub(crate) mod mft_raw;
pub mod name_index;
pub mod ocr;
pub mod ocr_ai;
pub mod ole;
#[cfg(all(test, feature = "perf-budgets"))]
mod perf_budgets;
pub mod picture;
pub mod semantic;
pub mod undelete;
pub mod usn;
#[cfg(windows)]
mod windows_ai;

pub use name_index::{NameIndex, Query as NameQuery};
