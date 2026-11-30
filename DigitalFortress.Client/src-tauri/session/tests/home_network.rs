use std::net::IpAddr;

use digital_fortress_session::matches_home_network;

fn matches(ranges: Option<&[&str]>, addresses: &[&str]) -> Result<bool, String> {
    let ranges = ranges.map(|ranges| {
        ranges
            .iter()
            .map(|range| (*range).to_owned())
            .collect::<Vec<_>>()
    });
    let addresses = addresses
        .iter()
        .map(|address| address.parse::<IpAddr>().unwrap())
        .collect::<Vec<_>>();
    matches_home_network(ranges.as_deref(), &addresses)
}

// @spec CLIENT-059 CLIENT-060
#[test]
fn omitted_and_empty_ranges_use_only_the_default_private_networks() {
    for ranges in [None, Some(&[][..])] {
        for address in [
            "10.0.0.0",
            "10.255.255.255",
            "172.16.0.0",
            "172.31.255.255",
            "192.168.0.0",
            "192.168.255.255",
            "fc00::",
            "fdff:ffff:ffff:ffff:ffff:ffff:ffff:ffff",
        ] {
            assert!(matches(ranges, &[address]).unwrap(), "{address}");
        }
        for address in [
            "9.255.255.255",
            "172.15.255.255",
            "172.32.0.0",
            "192.167.255.255",
            "127.0.0.1",
            "169.254.1.1",
            "::1",
            "fe80::1",
            "febf::1",
            "2001:db8::1",
        ] {
            assert!(!matches(ranges, &[address]).unwrap(), "{address}");
        }
    }
}

// @spec CLIENT-059 CLIENT-060
#[test]
fn configured_ranges_replace_defaults_and_match_any_address_by_prefix() {
    let ranges = [
        "172.20.12.34/20",
        "2001:db8:abcd:1234::1/60",
        "127.0.0.0/8",
        "fe80::/10",
    ];
    assert!(matches(Some(&ranges), &["203.0.113.1", "172.20.15.255"]).unwrap());
    assert!(matches(Some(&ranges), &["2001:db8:abcd:123f::1"]).unwrap());
    assert!(matches(Some(&ranges), &["127.0.0.1"]).unwrap());
    assert!(matches(Some(&ranges), &["fe80::1"]).unwrap());
    assert!(
        !matches(
            Some(&ranges),
            &["172.20.16.1", "2001:db8:abcd:1240::1", "10.1.2.3"]
        )
        .unwrap()
    );
    assert!(!matches(Some(&ranges), &[]).unwrap());
}

// @spec CLIENT-059 CLIENT-060
#[test]
fn invalid_ranges_are_reported_instead_of_granting_a_match() {
    for range in [
        "invalid",
        "10.0.0.0/33",
        "fd00::/129",
        "192.168.1.1",
        "fe80::1%2/64",
        "192.168.001.001/24",
    ] {
        assert!(matches(Some(&[range]), &["10.1.2.3"]).is_err(), "{range}");
    }
}
