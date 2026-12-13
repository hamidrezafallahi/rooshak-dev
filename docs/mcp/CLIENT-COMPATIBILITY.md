# R-MCP-10 — Client interoperability and connection guide

## Baseline and scope
R-MCP-09 exact head 9cc94f2c698b5d11bf25a248e58f81b5615618d7 passed CI 49104950802, 49104950737, 49104950752, 49104950768. PR #18 merged externally as a086893bd2c83e7c9fd917fd3e0feb99f0fd3e43; PR #19 remains draft at start. The 10 branch depends on its tested head and targets master for existing PR workflows. Review 19 first. No merge or deploy by this task.

Official C# MCP SDK 2.4.1, stateless Streamable HTTP, JSON-RPC 2.0. No second MCP server, SDK version change, new network endpoint or new business tool. R-MCP-10 adds an independent Python 3 standard-library wire client in the existing isolated Kestrel TLS / PostgreSQL fixture. It uses no SDK, mock result or production credentials. TLS certificate and hostname verified, network route fixed to loopback in CI. The actual pinned Studio Node worker is still mandatory in the same CI. The existing real OpenIddict customer PKCE/consent + C# SDK test now also checks fresh narrow-grant rediscovery after a broader token and denial of an admin tool. The Python fixture does not exercise browser consent; customer evidence remains separate TestServer/real identity DB.

## Endpoint and client matrix
| Endpoint | Authentication | Contract |
|---|---|---|
| /mcp | Anonymous | 14 public read tools; does not become protected when a service token is sent |
| /mcp/customer | OAuth authorization code + S256 PKCE, registered exact HTTPS redirect, independent human consent | customer tools according to scopes/actor; ownership and human checkout approval |
| /mcp/service | Provisioned confidential OAuth client_credentials, explicit resource and scope | frozen Studio 4 tools (read-only 2); SEO 4 tools; admin exact one tool per independent scope |
| /mcp/admin | Not mapped | Do not configure this endpoint |

The service resource is the canonical HTTPS issuer origin plus /mcp/service. Customer resource is distinct. Fetch protected-resource metadata at /.well-known/oauth-protected-resource/mcp/service or /customer respectively, and authorization-server metadata at /.well-known/oauth-authorization-server/api/service-identity/. Workload tokens are short-lived (5 minutes) and require current persisted grants, client marker and enabled capability. SEO/admin use one exact scope per token. Studio uses articles.read and, when permitted, articles.draft.write / articles.publish. No dynamic registration, browser Origin, legacy REST token, arbitrary redirect, local stdio endpoint or automatic write replay.

## Standard client connection
Use the exact configured HTTPS origin for each resource; do not assume public and service hosts are the same in a real environment. For a public standard MCP client, choose Streamable HTTP and the /mcp URL; no auth header. For a workload client, the operator provisions a confidential client in the existing identity store and configures the matching scope/flag; use client_credentials at the metadata-advertised token endpoint and send Authorization: Bearer <access_token>. The token exchange must include the resource field. Store credentials in the client secret store, never in the agent prompt, config committed to Git, or shell history. Reacquire token after expiry, never automatically resend a write with unknown outcome. Reconcile article writes with the original operation key. Do not send customer bearer to service or vice versa.

Minimal authorized local/staging shell example (placeholders only; no live request run by this task):

```bash
# Set MCP_ORIGIN to the actual authorized staging HTTPS origin first.
# MCP_TOKEN must be injected from your approved secret/token workflow.
curl --fail-with-body --silent --show-error \
  "$MCP_ORIGIN/mcp/service" \
  -H "Authorization: Bearer $MCP_TOKEN" \
  -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' \
  -H 'MCP-Protocol-Version: 2025-11-25' \
  --data '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"operator-check","version":"1.0"}}}'
```

A real client sends notifications/initialized, uses the negotiated protocol version, then tools/list and tools/call. Accept JSON or SSE responses. Inspect tool isError and structuredContent (HTTP 200 alone is not business success). Stateless transport requires no shared MCP session identifier; reconnect and rediscover with the current token. Respect request limits, 15-second deadline and configured HTTPS host. Do not turn off TLS verification or add browser Origin. No blind write retries or REST fallback.

## Mandatory acceptance
- Python: TLS+hostname, initialize/initialized, negotiated protocol version, exact discovery inventories, input schema no DI arguments, public read, unknown method, 401 and metadata, token resource/mixed-scope denial, reconnect, public bearer isolation, all five actual administrative PostgreSQL reads (including real domain discount selection), SEO inventory, cross-scope and publication denial, absent /mcp/admin and Origin rejection.
- Studio: pinned acca2e546cdae3c4d9c3a4c854fd51e38eb0fefa actual Node worker over TLS with previous 18/12/11/1/6 counters and reconciliation, unchanged runtime code. Both independent evidence and original TRX/counters must pass, no skip.
- C# customer: actual OAuth/PKCE consent, current token-specific discovery, actor ownership, narrow reconnect, cross-profile denial. Existing identity and public regression checks remain.

CI pending on exact head. No claim of live deployment, production reverse proxy, real browser consent, third-party desktop client certification (ChatGPT/Claude/Cursor/Codex), or exhaustive protocol conformance. Such clients differ in supported grant types/redirects and may require a compatible OAuth adapter; do not assume native client_credentials support. Real ingress, chunked-body limits, rate limits, financial sandbox/fulfillment, legacy ownership/concurrency, and operational release remain R-MCP-11 gates. No sensitive administrative mutations or new analytics collector.
