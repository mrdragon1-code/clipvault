//! ClipVault core: encrypted storage, secret filters, search and retention. No network, no logging of content.

pub mod db;
pub mod filters;
pub mod imaging;
pub mod model;
pub mod query;
pub mod sensitive;
pub mod settings;
