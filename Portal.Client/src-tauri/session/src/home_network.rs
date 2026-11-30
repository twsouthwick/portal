use std::net::IpAddr;

use ipnet::IpNet;
use network_interface::{NetworkInterface, NetworkInterfaceConfig};

const DEFAULT_CIDRS: [&str; 4] = ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7"];

fn parse_range(value: &str) -> Result<IpNet, String> {
    // ipnet accepts some malformed addresses that the standard IP parser rejects.
    if value
        .split_once('/')
        .and_then(|(address, _)| address.parse::<IpAddr>().ok())
        .is_none()
    {
        return Err(format!("Invalid homeNetworkCidrs entry '{value}'."));
    }
    value
        .parse()
        .map_err(|_| format!("Invalid homeNetworkCidrs entry '{value}'."))
}

pub(crate) fn validate_ranges(ranges: &[String]) -> Result<(), String> {
    for range in ranges {
        parse_range(range)?;
    }
    Ok(())
}

/// @spec CLIENT-055 CLIENT-056
pub fn matches_home_network(
    ranges: Option<&[String]>,
    addresses: &[IpAddr],
) -> Result<bool, String> {
    let networks = match ranges {
        Some(ranges) if !ranges.is_empty() => ranges
            .iter()
            .map(|range| parse_range(range))
            .collect::<Result<Vec<_>, _>>()?,
        _ => DEFAULT_CIDRS
            .iter()
            .map(|range| parse_range(range))
            .collect::<Result<Vec<_>, _>>()?,
    };
    Ok(addresses
        .iter()
        .any(|address| networks.iter().any(|network| network.contains(address))))
}

/// @spec CLIENT-056 CLIENT-058
pub fn home_network_status(ranges: Option<&[String]>) -> Result<bool, String> {
    let interfaces = NetworkInterface::show()
        .map_err(|error| format!("Could not inspect local network interfaces: {error}"))?;
    let addresses = interfaces
        .into_iter()
        .flat_map(|interface| interface.addr)
        .map(|address| address.ip())
        .collect::<Vec<_>>();
    matches_home_network(ranges, &addresses)
}
