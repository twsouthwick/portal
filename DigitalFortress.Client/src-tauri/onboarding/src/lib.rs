//! Manual Digital Fortress URL onboarding for the native client (issue #15).

mod origin;
mod pending;
mod probe;
mod store;

pub use origin::{OriginError, OriginPolicy, DigitalFortressOrigin};
pub use pending::PendingOrigin;
pub use probe::{
    PROBE_PATH, PROBE_TIMEOUT, DigitalFortressCheck, ProbeOutcome, check_digital_fortress, probe, probe_client,
    probe_digital_fortress,
};
pub use store::{StoreError, load_origin, save_origin};
