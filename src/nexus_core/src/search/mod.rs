//! Search: the instant file-name index (`name_index`) and a Tantivy full-text engine.

pub mod activity;
pub mod catalog;
pub mod content;
pub mod extract;
#[cfg(test)]
mod fuzz_readers;
pub mod kinds;
pub mod mail;
pub mod media;
pub(crate) mod mft_raw;
pub mod name_index;
pub mod ocr;
pub mod ole;
#[cfg(feature = "fulltext")]
mod tantivy_engine;
pub mod undelete;
pub mod usn;

pub use name_index::{NameIndex, Query as NameQuery};
#[cfg(feature = "fulltext")]
pub use tantivy_engine::{SearchEngine, SearchQuery, SearchResult};
