# lite-llm

Local inference stand-in for the reseller AppHost. OpenSpec changes that alter agent behavior belong on the capability id (`search-campaign`, `aquisition`), not on a separate LiteLLM spec, unless the proxy contract itself changes.

Workspace context: `workbench/AGENTS.md`. How `ResellerWorkflow` starts these processes: `reseller/README.md`.

| File | Role |
| --- | --- |
| `gptzero_mock.py` | `mock-llm`. OpenAI-compatible stand-in. Tests replace rules at runtime with `MockLlmRulesClient.SetRulesAsync` (`POST /mock/rules`). |
| `mock-responses.json` | Bundled mock rules. |
| `config` / Docker assets under `aspire-solution-architect/lite-llm` | Proxy config for a real LiteLLM process. This folder's AppHost wiring uses the emulator and then LiteLLM on port 4000. |

`ResellerWorkflow` starts `mock-llm`, then LiteLLM, and injects `LiteLLM__BaseUrl` and `LiteLLM__ApiKey` into `hub`. Capability code talks to that proxy through `AddLlmClients()` in `capabilities/common`. Do not call the mock URL from a capability project.

### Mock responses and transitive identity

Mock responses are inference outputs, not the source of truth for internal identity. Identity is established by the workflow/request:

- **Discovery**: `ExternalListingId` + `ListingUrl` with the source provider define a stable identity; the workflow creates the internal `ListingId`. `SearchCampaignService.GetIdentity` uses `provider:{sourceProviderId}:id:{externalListingId}` when an ID exists, otherwise a normalized absolute URL, and deduplicates against existing identities.
- **Itemization/valuation/qualification**: these return content/decisions, not internal listing IDs. The itemization handler attaches items to the context listing via `ListingId`; qualification receives the listing/campaign from context. The model cannot choose or swap another listing.
- **Achievements**: `ListingQualificationService` serializes persisted item records, and Aquisition carries `AchievementId`, `ListingId`, `CampaignId`, `SourceCapability`, and the item JSON as an estimated snapshot to be actualized later. Treat that JSON as a snapshot unless a new capability explicitly needs live references.

When adding or updating `mock-responses.json` rules:

1. Keep discovery identity consistent: unique external IDs/URLs per provider/campaign; content must match the URL/ID. Avoid duplicate identities (the second is silently skipped) or different IDs/URLs for the same physical item (creates duplicate listings). A missing external ID requires an absolute URL; an invalid URL fails the run.
2. Do not invent internal IDs or IDs the contract does not return. If a response schema includes an ID, use the workflow's expected value or omit it; never fabricate database IDs.
3. Keep itemization content aligned with the canned listing. The handler assigns `ListingId`, so a rule cannot re-target items. Do not return empty/duplicate items unless the scenario is testing that; include any new fields required by the agent contract.
4. Valuation, qualification, playbook, and approval responses are content/decision fields, not identity carriers. Avoid embedding IDs the workflow might mistake for canonical IDs; reason text is not identity.
5. Preserve ordering and transitive identity: itemization must persist before qualification/achievement when the achievement embeds item IDs. The current flow does this; do not reorder or emit achievements from pre-persistence placeholders (0). If a new capability needs a live reference, carry the ID/link explicitly and document it; do not rely on a JSON snapshot for mutable relationships.
6. For scenario overrides, use narrow `contains` markers and respect first-match ordering. Test identity-sensitive cases—duplicate external ID, missing ID/URL, duplicate content under different IDs—if dedupe or duplicate-listing behavior matters. Do not use mocks to bypass deterministic validation; if a mock creates illogical data, assert the workflow's intended handling rather than treating it as a happy path.
7. Static `mock-responses.json` changes require restarting `mock-llm`; runtime `/mock/rules` overrides are per test host and must not leak across AppHosts.

The AppHost `LiteLLM__ApiKey` in the workspace file is a local development key.
