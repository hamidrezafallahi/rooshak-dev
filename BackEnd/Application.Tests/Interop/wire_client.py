"""Independent CI-only MCP Streamable HTTP client. No SDK, external DNS or live credentials."""
import http.client
import json
import os
import re
import socket
import ssl
import urllib.parse
from pathlib import Path

HOST = "t05-wire.example.invalid"
PORT = 18443
ORIGIN = f"https://{HOST}:{PORT}"
SERVICE = "/mcp/service"
RESOURCE = ORIGIN + SERVICE
METADATA = "/.well-known/oauth-protected-resource/mcp/service"
ISSUER_META = "/.well-known/oauth-authorization-server/api/service-identity/"
TOKEN = "/api/service-identity/token"
PUBLIC = "/mcp"
VERSION = "2025-11-25"
SECRET = os.environ["WIRE_SECRET"]
TLS = ssl.create_default_context(cafile=os.environ["WIRE_CERT"])
ALLOWED = {PUBLIC, SERVICE, METADATA, ISSUER_META, TOKEN, "/mcp/admin"}
assert os.environ.get("CI") == "true"
assert TLS.check_hostname and TLS.verify_mode == ssl.CERT_REQUIRED


class LoopbackHTTPS(http.client.HTTPSConnection):
    def connect(self):
        # TLS validates the synthetic hostname; only the network route is test-local.
        raw = socket.create_connection(("127.0.0.1", PORT), self.timeout)
        try:
            self.sock = TLS.wrap_socket(raw, server_hostname=HOST)
        except BaseException:
            raw.close()
            raise


def request(path, method="POST", body=None, token=None, extra=None):
    assert path in ALLOWED
    headers = {"Accept": "application/json, text/event-stream"}
    if token:
        headers["Authorization"] = "Bearer " + token
    if isinstance(body, dict):
        headers["Content-Type"] = "application/json"
        body = json.dumps(body).encode()
    if extra:
        headers.update(extra)
    conn = LoopbackHTTPS(HOST, PORT, timeout=12, context=TLS)
    try:
        conn.request(method, path, body=body, headers=headers)
        response = conn.getresponse()
        data = response.read(1024 * 1024 + 1)
        assert len(data) <= 1024 * 1024
        assert not 300 <= response.status < 400, "unexpected redirect"
        return response.status, {k.lower(): v for k, v in response.getheaders()}, data
    finally:
        conn.close()


def exchange(client, scope, resource=RESOURCE, ok=True):
    form = urllib.parse.urlencode({"grant_type": "client_credentials",
                                  "client_id": client, "client_secret": SECRET,
                                  "scope": scope, "resource": resource}).encode()
    status, _, raw = request(TOKEN, body=form,
                             extra={"Content-Type": "application/x-www-form-urlencoded"})
    if not ok:
        assert 400 <= status < 500, "token denial expected"
        assert "access_token" not in json.loads(raw)
        return None
    assert status == 200, "token issuance failed"
    payload = json.loads(raw)
    assert payload["token_type"].lower() == "bearer"
    assert 0 < payload["expires_in"] <= 300
    assert "refresh_token" not in payload
    return payload["access_token"]


def decode(headers, raw):
    if "text/event-stream" in headers.get("content-type", ""):
        for line in raw.decode().splitlines():
            if line.startswith("data:"):
                value = json.loads(line[5:].strip())
                if "result" in value or "error" in value:
                    return value
        raise AssertionError("no SSE JSON-RPC response")
    return json.loads(raw)


class Client:
    def __init__(self, path, token=None):
        self.path, self.token = path, token
        self.version = VERSION
        self.counter = 0
        result = self.rpc("initialize", {"protocolVersion": VERSION,
                          "capabilities": {}, "clientInfo": {"name": "rooshak-independent-ci", "version": "1.0"}})
        self.version = result["protocolVersion"]
        assert re.fullmatch(r"\d{4}-\d{2}-\d{2}", self.version)
        assert "tools" in result["capabilities"]
        assert result["serverInfo"]["name"]
        status, _, raw = request(path, body={"jsonrpc": "2.0", "method": "notifications/initialized"},
                                 token=token, extra={"MCP-Protocol-Version": self.version})
        assert status == 202 and not raw, "notification must be accepted without response"

    def rpc(self, method, params=None, denied=False):
        self.counter += 1
        msg = {"jsonrpc": "2.0", "id": self.counter, "method": method}
        if params is not None:
            msg["params"] = params
        status, headers, raw = request(self.path, body=msg, token=self.token,
                                       extra={"MCP-Protocol-Version": self.version})
        if denied and status >= 400:
            assert status < 500
            return None
        assert status == 200, "unexpected JSON-RPC HTTP status"
        # The host is stateless: no session token is needed or replayed across calls.
        assert "mcp-session-id" not in headers
        assert "no-store" in headers.get("cache-control", "")
        result = decode(headers, raw)
        assert result["jsonrpc"] == "2.0" and result["id"] == self.counter
        if denied:
            assert "error" in result or result.get("result", {}).get("isError") is True
            return None
        assert "error" not in result, "unexpected JSON-RPC error"
        return result["result"]

    def tools(self, expected):
        tools = self.rpc("tools/list")["tools"]
        assert sorted(t["name"] for t in tools) == sorted(expected), "unexpected tool inventory"
        for t in tools:
            schema = t["inputSchema"]
            assert schema.get("type") == "object"
            assert not {"services", "sender", "cancellationToken", "accessor",
                        "httpContext", "authorization"}.intersection(schema.get("properties", {}))
        return {t["name"]: t for t in tools}

    def call(self, name, args=None, denied=False):
        result = self.rpc("tools/call", {"name": name, "arguments": args or {}}, denied)
        if denied:
            return
        assert not result.get("isError"), "tool returned error"
        return result


PUBLIC_TOOLS = ["compare_products", "get_article", "get_faq", "get_page_metadata",
                "get_product_availability", "get_product_details", "get_product_specifications",
                "get_store_info", "list_brands", "list_categories", "list_public_offers",
                "list_shipping_methods", "search_articles", "search_products"]
ARTICLE_TOOLS = ["content_health", "create_article_draft", "get_operation_status", "publish_article"]
SEO_TOOLS = ["audit_article_metadata", "get_admin_seo_inventory",
             "list_article_refresh_candidates", "suggest_article_internal_links"]
ADMIN = {"admin.catalog.read": "list_admin_products", "admin.inventory.read": "list_admin_low_stock",
         "admin.pricing.read": "get_admin_offer_price", "admin.discounts.read": "list_admin_discounts",
         "admin.orders.read": "get_admin_order_summary"}

status, headers, _ = request(SERVICE, body={"jsonrpc": "2.0", "id": 1, "method": "tools/list"})
assert status == 401
# Some frameworks emit multiple WWW-Authenticate headers. The resource metadata URL
# is asserted independently below, while the existing C# test checks the challenge.
status, _, raw = request(METADATA, method="GET")
assert status == 200
metadata = json.loads(raw)
assert metadata["resource"] == RESOURCE
assert metadata["authorization_servers"] == [ORIGIN + "/api/service-identity/"]
assert set(ADMIN) | {"admin.seo.read", "articles.read", "articles.draft.write", "articles.publish"} <= set(metadata["scopes_supported"])
status, _, raw = request(ISSUER_META, method="GET")
assert status == 200
assert json.loads(raw)["token_endpoint"] == ORIGIN + TOKEN

report_id = os.environ["WIRE_REPORTS"]
exchange(report_id, "admin.catalog.read admin.inventory.read", ok=False)
exchange(report_id, "admin.seo.read", ORIGIN + "/mcp/customer", ok=False)
exchange(os.environ["WIRE_READER"], "admin.catalog.read", ok=False)

public = Client(PUBLIC)
public_tools = public.tools(PUBLIC_TOOLS)
assert all(t["annotations"]["readOnlyHint"] for t in public_tools.values())
assert "Rooshak" in json.dumps(public.call("get_store_info"))
public.call("publish_article", denied=True)
public.rpc("rooshak/unsupported-method", denied=True)
assert Client(PUBLIC).tools(PUBLIC_TOOLS).keys() == public_tools.keys()

studio_token = exchange(os.environ["WIRE_STUDIO"], "articles.read articles.draft.write articles.publish")
studio = Client(SERVICE, studio_token)
studio.tools(ARTICLE_TOOLS)
health = studio.call("content_health")["structuredContent"]
assert health["profile"] == "content-article-mcp-v1" and health["resource"] == RESOURCE
studio.call("list_admin_products", denied=True)
Client(PUBLIC, studio_token).tools(PUBLIC_TOOLS)
reader = Client(SERVICE, exchange(os.environ["WIRE_READER"], "articles.read"))
reader.tools(["content_health", "get_operation_status"])
reader.call("publish_article", denied=True)

seo = Client(SERVICE, exchange(report_id, "admin.seo.read"))
seo.tools(SEO_TOOLS)
seo_report = seo.call("get_admin_seo_inventory")["structuredContent"]
assert seo_report["profile"] == "seo-ops-mcp-v1"
assert seo_report["payload"]["trafficAnalytics"] == "not_supported"
seo.call("list_admin_products", denied=True)

for scope, tool in ADMIN.items():
    c = Client(SERVICE, exchange(report_id, scope))
    assert c.tools([tool])[tool]["annotations"]["readOnlyHint"] is True
    args = {"offerId": int(os.environ["WIRE_OFFER"])} if scope == "admin.pricing.read" else {}
    if scope in ("admin.catalog.read", "admin.discounts.read"):
        args = {"take": 30}
    result = c.call(tool, args)["structuredContent"]
    assert result["profile"] == "admin-read-mcp-v1" and result["status_code"] == 200
    payload = result["payload"]
    if scope == "admin.catalog.read":
        assert any(os.environ["WIRE_CATALOG"] + "-inactive" == item["name"] for item in payload["items"])
    if scope == "admin.inventory.read":
        assert any(item["id"] == int(os.environ["WIRE_OFFER"]) and item["inventory"] == 2 for item in payload["items"])
    if scope == "admin.pricing.read":
        assert payload["basePrice"] == 1000 and payload["effectivePrice"] == 900
        assert payload["appliedDiscountId"] == int(os.environ["WIRE_DISCOUNT"])
    if scope == "admin.discounts.read":
        assert any(item["id"] == int(os.environ["WIRE_DISCOUNT"]) for item in payload["items"])
    if scope == "admin.orders.read":
        assert set(payload) == {"fromUtc", "toUtc", "counts"}
    c.call("publish_article", denied=True)
    c.call(next(t for t in ADMIN.values() if t != tool), denied=True)

# Reconnect to same protected resource with a different token without session state.
Client(SERVICE, studio_token).tools(ARTICLE_TOOLS)
status, _, _ = request(PUBLIC, body={"jsonrpc": "2.0", "id": 1, "method": "tools/list"},
                       extra={"Origin": "https://untrusted.invalid"})
assert status == 403
status, _, _ = request("/mcp/admin", body={"jsonrpc": "2.0", "id": 1, "method": "tools/list"})
assert status == 404

evidence = {"publicTools": len(PUBLIC_TOOLS), "studioTools": len(ARTICLE_TOOLS),
            "readerTools": 2, "seoTools": len(SEO_TOOLS), "adminProfiles": len(ADMIN),
            "tlsVerified": True, "statelessReconnect": True, "crossScopeDenied": True,
            "actualPricing": True}
with Path(os.environ["WIRE_EVIDENCE"]).open("x") as f:
    json.dump(evidence, f)
print("R-MCP-10 independent wire PASS: 14 public, 4 Studio, 2 reader, 4 SEO, 5 admin profiles; TLS and domain pricing verified")
