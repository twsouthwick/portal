# Arrow: Identity and Access

OIDC sign-in, role mapping, and authorization for Digital Fortress routes and site
content.

## Work Tracking

Status, next steps, and verification gaps are tracked in GitHub Issues under
[#108](https://github.com/twsouthwick/portal/issues/108). This page is
navigation only; update it when references or spec ranges change.

## References

### HLD
- `docs/high-level-design.md` — Approach, System Design, Open Questions

### LLD
- `docs/intent/identity-and-access/identity-and-access-design.md`

### EARS
- `docs/intent/identity-and-access/identity-and-access-specs.md`

### Tests
- `DigitalFortress.Web.Tests/AuthenticationTests.cs`
- `DigitalFortress.AotSmokeTests/Program.cs`
- `DigitalFortress.Web.Tests/SiteContentTests.cs`
- `DigitalFortress.Web.Tests/ClientManifestEndpointTests.cs`
- `DigitalFortress.Web.Tests/UserProfileEndpointTests.cs`
- `DigitalFortress.Web.Tests/UserProfileChangeTests.cs`

### Code
- `DigitalFortress.Web/Program.cs`
- `DigitalFortress.Web/AntiforgeryRoots.cs`
- `DigitalFortress.Web/Services/SiteDetailsExtensions.cs`
- `DigitalFortress.Web/Services/ClientManifestEndpointExtensions.cs`
- `DigitalFortress.Web/Services/NativeOidcMetadataEndpointExtensions.cs`
- `DigitalFortress.Web/Services/UserProfileEndpointExtensions.cs`
- `DigitalFortress.Web/Services/UserProfileService.cs`
- `DigitalFortress.Web/Components/SiteProvider.razor`
- `DigitalFortress.AppHost/AppHost.cs`
- `DigitalFortress.AppHost/Authelia/configuration.yml`
- `DigitalFortress.AppHost/Authelia/users.yml`
- `DigitalFortress.AppHost/AutheliaResource.cs`

## Architecture

**Purpose:** Authenticate Digital Fortress users and apply role checks to site discovery
and protected content requests.

**Key components:** OIDC/cookie setup in `Program.cs`; role policy and content
endpoint in `SiteDetailsExtensions.cs`; role-aware UI filtering in
`SiteProvider.razor`; development identity configuration in Authelia.

## Spec Coverage

| Category | Spec IDs |
|---|---|
| Authentication, role policy, logout, content access | AUTH-001, AUTH-002, AUTH-003, AUTH-004, AUTH-005, AUTH-006 |
| Local identity token claims and native refresh lifetime | AUTH-007, AUTH-042 |
| Client manifest endpoint (#7) | AUTH-008, AUTH-009, AUTH-010, AUTH-011, AUTH-012, AUTH-013, AUTH-014, AUTH-015, AUTH-016 |
| Manifest version header | AUTH-023 |
| Development OpenAPI (#7) | AUTH-017, AUTH-018, AUTH-019 |
| Native OIDC discovery (#12) | AUTH-020, AUTH-021, AUTH-022 |
| Live manifest notifications | AUTH-024, AUTH-025, AUTH-026, AUTH-027, AUTH-028 |
| User profile authentication and API | AUTH-029–AUTH-041 |

## Key Findings

1. `Program.cs` configures OIDC code flow with PKCE and maps `groups` as roles
   (`DigitalFortress.Web/Program.cs:30-72`).
2. The content endpoint performs its own site-role check
   (`DigitalFortress.Web/Services/SiteDetailsExtensions.cs:70-101`).
3. `IsPrivate` and `IsInternal` do not participate in this endpoint's role
   check; their access implications need owner review.
