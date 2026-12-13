import { createHash, createHmac, timingSafeEqual } from 'node:crypto';
import { cookies } from 'next/headers';
import { ACCESS_COOKIE } from '@lib/auth-cookies';

export const dynamic = 'force-dynamic';
export const runtime = 'nodejs';

const fields = ['client_id', 'redirect_uri', 'response_type', 'scope', 'state',
  'code_challenge', 'code_challenge_method', 'resource', 'response_mode'] as const;
const scopeLabels: Record<string, string> = {
  'customer.profile.read': 'مشاهده پروفایل / Read profile',
  'customer.addresses.read': 'مشاهده آدرس‌ها / Read addresses',
  'customer.orders.read': 'مشاهده سفارش‌ها / Read orders',
  'customer.cart.read': 'مشاهده سبد خرید / Read cart',
  'customer.cart.write': 'افزودن، تغییر تعداد و حذف اقلام سبد خرید / Edit cart items',
  'customer.checkout.read': 'محاسبه پیش‌فاکتور و روش‌های پرداخت بدون ثبت سفارش / Preview checkout without placing an order',
  'customer.checkout.write': 'آماده‌سازی درخواست سفارش؛ ثبت فقط پس از تأیید مستقل شما / Prepare order request; separate confirmation required',
};
const headers = {
  'Cache-Control': 'private, no-store',
  'Content-Security-Policy': "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'",
  'Referrer-Policy': 'no-referrer',
  'X-Content-Type-Options': 'nosniff',
  'X-Frame-Options': 'DENY',
};
function escape(value: unknown): string {
  const chars: Record<string, string> = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' };
  return String(value ?? '').replace(/[&<>"']/g, c => chars[c] ?? c);
}
function html(body: string, status = 200) {
  return new Response(`<!doctype html><html lang="fa" dir="rtl"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>روشاک — مجوز اتصال ایجنت</title><style>body{font:16px/1.7 system-ui,sans-serif;background:#f7f7f7;color:#222;margin:0}main{max-width:640px;margin:32px auto;padding:24px;background:white;border:1px solid #ddd;border-radius:12px}button,a{font:inherit}button{padding:10px 18px;margin:8px;cursor:pointer}code{overflow-wrap:anywhere;direction:ltr;unicode-bidi:isolate}li{margin:8px 0}</style><main><h1>مجوز اتصال ایجنت / Agent access</h1>${body}</main></html>`, {
    status, headers: { ...headers, 'Content-Type': 'text/html; charset=utf-8' },
  });
}
function config() {
  try {
    const issuer = new URL(process.env.CUSTOMER_OAUTH_ISSUER ?? '');
    const consent = new URL(process.env.CUSTOMER_OAUTH_CONSENT_ORIGIN ?? '');
    const secret = process.env.CUSTOMER_OAUTH_CONSENT_SECRET ?? '';
    if (issuer.protocol !== 'https:' || issuer.pathname !== '/api/service-identity/' ||
      issuer.username || issuer.password || issuer.search || issuer.hash ||
      consent.protocol !== 'https:' || consent.pathname !== '/' ||
      consent.username || consent.password || consent.search || consent.hash ||
      Buffer.byteLength(secret) < 32) return null;
    return { issuer, consent, secret };
  } catch { return null; }
}
type Config = NonNullable<ReturnType<typeof config>>;
function requestFields(params: URLSearchParams, cfg: Config): string[] | null {
  if (fields.some(k => params.getAll(k).length !== 1)) return null;
  const values = fields.map(k => params.get(k)!);
  const [id, callback, response, scope, state, challenge, method, resource, mode] = values;
  if (!/^customer-client-[a-z0-9._-]{1,48}$/.test(id) || response !== 'code' || mode !== 'query' ||
    method !== 'S256' || !/^[A-Za-z0-9_-]{43}$/.test(challenge) || state.length < 16 || state.length > 512 ||
    resource !== cfg.issuer.origin + '/mcp/customer' || callback.length > 500) return null;
  const scopes = scope.split(' ');
  if (!scopes.length || scopes.some(s => !Object.hasOwn(scopeLabels, s)) || new Set(scopes).size !== scopes.length) return null;
  try {
    const url = new URL(callback);
    if (url.protocol !== 'https:' || url.username || url.password || url.search || url.hash || url.href !== callback) return null;
  } catch { return null; }
  return values;
}
function ticket(cfg: Config, access: string, operation: string, values: string[], expires: number) {
  return createHmac('sha256', cfg.secret).update(JSON.stringify([
    operation, values, expires, createHash('sha256').update(access).digest('hex'),
  ])).digest('hex');
}
function validTicket(cfg: Config, access: string, operation: string, values: string[], params: URLSearchParams) {
  const expiry = Number(params.get('expires'));
  const provided = params.get('ticket') ?? '';
  if (!Number.isSafeInteger(expiry) || expiry < Date.now() || expiry > Date.now() + 300000 || !/^[a-f0-9]{64}$/.test(provided)) return false;
  return timingSafeEqual(Buffer.from(provided, 'hex'), Buffer.from(ticket(cfg, access, operation, values, expiry), 'hex'));
}
function hidden(name: string, value: string) { return `<input type="hidden" name="${escape(name)}" value="${escape(value)}">`; }
function signed(cfg: Config, access: string, op: string, values: string[]) {
  const expires = Date.now() + 300000;
  return hidden('operation', op) + hidden('expires', String(expires)) + hidden('ticket', ticket(cfg, access, op, values, expires));
}
async function upstream(cfg: Config, access: string, path: string, body?: URLSearchParams) {
  return fetch(new URL(path, cfg.issuer.origin), {
    method: body ? 'POST' : 'GET',
    headers: { Authorization: 'Bearer ' + access, ...(body ? { 'Content-Type': 'application/x-www-form-urlencoded' } : {}) },
    body, cache: 'no-store', redirect: 'manual', signal: AbortSignal.timeout(10000),
  });
}

export async function GET(req: Request) {
  const cfg = config();
  if (!cfg) return html('این قابلیت هنوز فعال نیست. / Not enabled.', 404);
  const params = new URL(req.url).searchParams;
  const access = (await cookies()).get(ACCESS_COOKIE)?.value;
  if (!access) return html('<p>ابتدا در تب جداگانه وارد حساب روشاک شوید، سپس همین صفحه را دوباره بارگذاری کنید.</p><a href="/fa/register" target="_blank" rel="noopener noreferrer">ورود به حساب / Sign in</a>', 401);
  try {
    const session = await upstream(cfg, access, '/api/customer-oauth/session');
    if (!session.ok) return html('<p>نشست معتبر مشتری لازم است. در تب جداگانه دوباره وارد حساب شوید و صفحه را بارگذاری کنید.</p><a href="/fa/register" target="_blank" rel="noopener noreferrer">Sign in</a>', 401);
    const account = await session.json() as { displayName: string };
    const label = `<p>حساب فعلی / Current account: <strong>${escape(account.displayName)}</strong></p>`;
    if (!params.has('client_id')) {
      const result = await upstream(cfg, access, '/api/customer-oauth/grants');
      if (!result.ok) return html('فهرست مجوزها در دسترس نیست.', 503);
      const data = await result.json() as { items: { id: string; clientId: string; scopes: string[] }[] };
      return html(label + '<h2>مجوزهای فعلی / Active grants</h2>' + (data.items.length ? data.items.map(g =>
        `<section><p><code>${escape(g.clientId)}</code></p><ul>${g.scopes.map(s => '<li>' + escape(scopeLabels[s] ?? s) + '</li>').join('')}</ul><form method="post" action="/auth/agent-consent">${signed(cfg, access, 'revoke', [g.id])}${hidden('id', g.id)}<button type="submit">لغو مجوز / Revoke</button></form></section>`).join('') : '<p>مجوز فعالی ندارید.</p>') + `<form method="post" action="/auth/agent-consent">${signed(cfg, access, 'revoke-all', [])}<button type="submit">لغو تمام مجوزهای ایجنت / Revoke all</button></form>`);
    }
    const values = requestFields(params, cfg);
    if (!values) return html('درخواست نامعتبر است. / Invalid request.', 400);
    return html(label + `<p>کلاینت <code>${escape(values[0])}</code> درخواست دسترسی زیر را دارد:</p><ul>${values[3].split(' ').map(s => '<li>' + escape(scopeLabels[s]) + '</li>').join('')}</ul><p>مقصد بازگشت: <code>${escape(values[1])}</code></p><p>این مجوز به ایجنت اجازه پرداخت یا ثبت مستقیم سفارش نمی‌دهد. ثبت سفارش مستلزم تأیید جداگانه شما در صفحه اختصاصی روشاک است. مشاهده پروفایل، آدرس و سفارش فقط با مجوز متناظر انجام می‌شود. با مجوز خواندن و تغییر سبد خرید، در صورت فعال بودن قابلیت در محیط آزمایشی، ایجنت می‌تواند اقلام سبد را اضافه، کم یا حذف کند. هیچ پرداختی از طریق این مجوز انجام نمی‌شود. دسترسی را می‌توانید لغو کنید.</p><form method="post" action="/auth/agent-consent">${signed(cfg, access, 'consent', values)}${fields.map((k, i) => hidden(k, values[i])).join('')}<button type="submit" name="decision" value="approve">تأیید / Allow</button><button type="submit" name="decision" value="deny">رد / Deny</button></form><p><a href="/auth/agent-consent">مدیریت مجوزهای قبلی</a></p>`);
  } catch { return html('سرویس مجوز در دسترس نیست. / Service unavailable.', 503); }
}
export async function POST(req: Request) {
  const cfg = config();
  if (!cfg) return html('Not enabled.', 404);
  // Cookies are not forwarded unless the submission originated at the configured storefront.
  if (req.headers.get('origin') !== cfg.consent.origin ||
    (req.headers.has('sec-fetch-site') && req.headers.get('sec-fetch-site') !== 'same-origin') ||
    !req.headers.get('content-type')?.startsWith('application/x-www-form-urlencoded'))
    return html('Invalid origin.', 403);
  const access = (await cookies()).get(ACCESS_COOKIE)?.value;
  if (!access) return html('Sign in again.', 401);
  if (Number(req.headers.get('content-length') ?? '0') > 8192) return html('Request too large.', 413);
  const raw = await req.text();
  if (raw.length > 8192) return html('Request too large.', 413);
  const params = new URLSearchParams(raw);
  if ([...params.keys()].some(k => params.getAll(k).length !== 1)) return html('Invalid request.', 400);
  try {
    if (params.get('operation') === 'revoke-all') {
      if (!validTicket(cfg, access, 'revoke-all', [], params)) return html('Invalid consent session.', 403);
      const result = await upstream(cfg, access, '/api/customer-oauth/grants/revoke-all', new URLSearchParams());
      if (!result.ok) return html('لغو مجوزها تأیید نشد.', result.status);
      return new Response(null, { status: 303, headers: { ...headers, Location: '/auth/agent-consent' } });
    }
    if (params.get('operation') === 'revoke') {
      const id = params.get('id') ?? '';
      if (!/^[A-Za-z0-9-]{1,100}$/.test(id) || !validTicket(cfg, access, 'revoke', [id], params)) return html('Invalid consent session.', 403);
      const result = await upstream(cfg, access, '/api/customer-oauth/grants/' + encodeURIComponent(id) + '/revoke', new URLSearchParams());
      if (!result.ok) return html('لغو مجوز تأیید نشد. / Revocation not confirmed.', result.status);
      return new Response(null, { status: 303, headers: { ...headers, Location: '/auth/agent-consent' } });
    }
    const values = requestFields(params, cfg);
    if (params.get('operation') !== 'consent' || !values || !validTicket(cfg, access, 'consent', values, params) ||
      !['approve', 'deny'].includes(params.get('decision') ?? '')) return html('Invalid consent session.', 403);
    const body = new URLSearchParams(fields.map((k, i): [string, string] => [k, values[i]]));
    body.set('decision', params.get('decision')!);
    const result = await upstream(cfg, access, '/api/service-identity/authorize', body);
    const location = result.headers.get('location');
    if (![302, 303].includes(result.status) || !location) return html('صدور مجوز تأیید نشد. / Authorization not confirmed.', 400);
    const target = new URL(location);
    const registered = new URL(values[1]);
    if (target.origin !== registered.origin || target.pathname !== registered.pathname || target.username || target.password || target.hash ||
      target.searchParams.get('state') !== values[4] ||
      (target.searchParams.has('code') === target.searchParams.has('error')))
      return html('Invalid authorization response.', 502);
    return new Response(null, { status: 303, headers: { ...headers, Location: target.href } });
  } catch { return html('Authorization service unavailable.', 503); }
}
