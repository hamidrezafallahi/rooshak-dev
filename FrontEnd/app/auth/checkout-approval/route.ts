import { createHash, createHmac, timingSafeEqual } from 'node:crypto';
import { cookies } from 'next/headers';
import { ACCESS_COOKIE } from '@lib/auth-cookies';

export const dynamic = 'force-dynamic';
export const runtime = 'nodejs';
const headers = {
  'Cache-Control': 'private, no-store',
  'Content-Security-Policy': "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'",
  'Referrer-Policy': 'no-referrer', 'X-Content-Type-Options': 'nosniff', 'X-Frame-Options': 'DENY',
};
const uuid = /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/;
const digest = /^[a-f0-9]{64}$/;
function esc(value: unknown) {
  const map: Record<string, string> = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' };
  return String(value ?? '').replace(/[&<>"']/g, c => map[c] ?? c);
}
function html(body: string, status = 200) {
  return new Response(`<!doctype html><html lang="fa" dir="rtl"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>تأیید سفارش روشاک</title><style>body{font:16px/1.8 system-ui,sans-serif;background:#f7f7f7;color:#222;margin:0}main{max-width:680px;margin:32px auto;padding:24px;background:white;border:1px solid #ddd;border-radius:12px}button{font:inherit;padding:12px 20px;margin:8px}code{overflow-wrap:anywhere;direction:ltr;unicode-bidi:isolate}li{margin:8px 0}</style><main><h1>تأیید مستقل سفارش</h1>${body}</main></html>`, {status,headers:{...headers,'Content-Type':'text/html; charset=utf-8'}});
}
function config() {
  try {
    const issuer = new URL(process.env.CUSTOMER_OAUTH_ISSUER ?? '');
    const consent = new URL(process.env.CUSTOMER_OAUTH_CONSENT_ORIGIN ?? '');
    const secret = process.env.CUSTOMER_CHECKOUT_APPROVAL_SECRET ?? '';
    if (issuer.protocol !== 'https:' || issuer.pathname !== '/api/service-identity/' ||
      issuer.username || issuer.password || issuer.search || issuer.hash ||
      consent.protocol !== 'https:' || consent.pathname !== '/' || consent.username || consent.password || consent.search || consent.hash ||
      Buffer.byteLength(secret) < 32) return null;
    return { issuer, consent, secret, resource: issuer.origin + '/mcp/customer' };
  } catch { return null; }
}
type Config = NonNullable<ReturnType<typeof config>>;
type Receipt = { operationId: string; state: string; quoteRevision: string; finalPrice: string; priceUnit: string; approvalExpiresUnix: number; orderId: number | null; paymentState?: string | null };
type Review = {
  receipt: Receipt; clientId: string; addressName: string | null; fullAddress: string | null; city: string | null; state: string | null; postalCode: string | null; phoneNumber: string | null;
  quote: { items: {name: string; variantName: string | null; variantValue: string | null; quantity: number; unitPrice: string}[];
    merchandiseSubtotal: string; productDiscount: string; couponDiscount: string; shippingCost: string; finalPrice: string;
    shippingMethodTitle: string; paymentMethodTitle: string; priceUnit: string; };
};
function sign(cfg: Config, access: string, domain: string, id: string, revision: string, decision: string, expires: number) {
  const hash = createHash('sha256').update(access).digest('hex');
  return createHmac('sha256', cfg.secret).update([domain,id,revision,decision,String(expires),cfg.resource,hash].join('\n')).digest('hex');
}
function hidden(name: string, val: string) { return `<input type="hidden" name="${esc(name)}" value="${esc(val)}">`; }
function form(cfg: Config, access: string, receipt: Receipt, decision: string, label: string) {
  const expiry = Math.min(Math.floor(Date.now()/1000)+300, receipt.approvalExpiresUnix);
  const fields: Record<string,string> = { id:receipt.operationId, revision:receipt.quoteRevision, decision, expires:String(expiry),
    ticket:sign(cfg,access,'rooshak-checkout-browser-v1',receipt.operationId,receipt.quoteRevision,decision,expiry) };
  return `<form method="post" action="/auth/checkout-approval">${Object.entries(fields).map(([k,v])=>hidden(k,v)).join('')}<button type="submit">${esc(label)}</button></form>`;
}
async function upstream(cfg: Config, access: string, id: string, body?: URLSearchParams) {
  return fetch(new URL('/api/customer-oauth/checkout/'+id,cfg.issuer.origin), {
    method:body?'POST':'GET', headers:{Authorization:'Bearer '+access,...(body?{'Content-Type':'application/x-www-form-urlencoded'}:{})},
    body, cache:'no-store', redirect:'manual', signal:AbortSignal.timeout(20000),
  });
}
function login() { return html('<p>برای تأیید سفارش ابتدا در تب جداگانه وارد حساب روشاک شوید و این صفحه را دوباره بارگذاری کنید.</p><a href="/fa/register" target="_blank" rel="noopener noreferrer">ورود</a>',401); }
function receiptPage(r: Receipt) {
  return html(`<p>وضعیت: <code>${esc(r.state)}</code></p><p>شناسه درخواست: <code>${esc(r.operationId)}</code></p>${r.orderId!=null?`<p>شماره سفارش: ${esc(r.orderId)}</p><p>${r.state==='paid'?'پرداخت سفارش تأیید شده است.':'این ثبت سفارش به معنی پرداخت نیست.'}</p>`:''}<p>مبلغ: ${esc(r.finalPrice)} تومان</p>${r.orderId!=null&&["committed","reconcile_required","paid"].includes(r.state)?`<p><a href="/auth/managed-payment?id=${esc(r.operationId)}">پرداخت یا پیگیری نتیجه پرداخت</a></p>`:""}<p><a href="/auth/checkout-approval?id=${esc(r.operationId)}">بررسی مجدد وضعیت</a></p>`);
}
export async function GET(req: Request) {
  const cfg = config();
  if (!cfg) return html('قابلیت فعال نیست.',404);
  const params = new URL(req.url).searchParams;
  const id = params.get('id') ?? '';
  if (params.getAll('id').length !== 1 || !uuid.test(id)) return html('درخواست نامعتبر.',400);
  const access = (await cookies()).get(ACCESS_COOKIE)?.value;
  if (!access) return login();
  try {
    const result = await upstream(cfg,access,id);
    if (result.status===401) return login();
    if (!result.ok) return html('درخواست قابل تأیید نیست یا پیش‌فاکتور تغییر کرده است. وضعیت را بررسی کنید.',result.status);
    const data = await result.json() as {review:Review;commitEnabled:boolean};
    const r = data.review;
    if (r.receipt.operationId!==id || !digest.test(r.receipt.quoteRevision)) return html('پاسخ نامعتبر.',502);
    if (r.receipt.state!=='pending') return receiptPage(r.receipt);
    const q = r.quote;
    return html(`<p>درخواست کلاینت <code>${esc(r.clientId)}</code></p><p>آدرس ارسال: ${esc(r.addressName)}، ${esc(r.state)}، ${esc(r.city)}، ${esc(r.fullAddress)} — کد پستی: ${esc(r.postalCode)} — تماس: ${esc(r.phoneNumber)}</p><ul>${q.items.map(i=>`<li>${esc(i.name)} ${esc(i.variantName)} ${esc(i.variantValue)} — تعداد ${esc(i.quantity)} — قیمت واحد ${esc(i.unitPrice)} تومان</li>`).join('')}</ul><p>روش ارسال: ${esc(q.shippingMethodTitle)} / روش پرداخت: ${esc(q.paymentMethodTitle)}</p><p>محصولات: ${esc(q.merchandiseSubtotal)}؛ تخفیف محصولات: ${esc(q.productDiscount)}؛ تخفیف کوپن: ${esc(q.couponDiscount)}؛ ارسال: ${esc(q.shippingCost)} تومان</p><p><strong>مبلغ نهایی: ${esc(q.finalPrice)} تومان</strong></p><p>تأیید، سفارش را ثبت و موجودی را برای ۱۵ دقیقه رزرو می‌کند؛ پرداخت انجام نمی‌شود.</p>${data.commitEnabled?form(cfg,access,r.receipt,'approve','تأیید و ثبت سفارش'):'<p>ثبت سفارش در این محیط غیرفعال است.</p>'}${form(cfg,access,r.receipt,'deny','رد درخواست')}`);
  } catch { return html('وضعیت در دسترس نیست؛ دوباره همین درخواست را بررسی کنید.',503); }
}
export async function POST(req: Request) {
  const cfg = config();
  if (!cfg) return html('قابلیت فعال نیست.',404);
  if (req.headers.get('origin')!==cfg.consent.origin ||
    (req.headers.has('sec-fetch-site') && req.headers.get('sec-fetch-site')!=='same-origin') ||
    !req.headers.get('content-type')?.startsWith('application/x-www-form-urlencoded')) return html('مبدأ نامعتبر.',403);
  const access = (await cookies()).get(ACCESS_COOKIE)?.value;
  if (!access) return login();
  if (Number(req.headers.get('content-length') ?? '0')>4096) return html('درخواست بزرگ است.',413);
  const raw = await req.text();
  if (raw.length>4096) return html('درخواست بزرگ است.',413);
  const p = new URLSearchParams(raw);
  if ([...p.keys()].length!==5 || ['id','revision','decision','expires','ticket'].some(k=>p.getAll(k).length!==1)) return html('درخواست نامعتبر.',400);
  const id=p.get('id')??'', rev=p.get('revision')??'', decision=p.get('decision')??'', ticket=p.get('ticket')??'', expiry=Number(p.get('expires'));
  const now=Math.floor(Date.now()/1000);
  if (!uuid.test(id)||!digest.test(rev)||!digest.test(ticket)||!['approve','deny'].includes(decision)||
    !Number.isSafeInteger(expiry)||expiry<=now||expiry>now+300||
    !timingSafeEqual(Buffer.from(ticket,'hex'),Buffer.from(sign(cfg,access,'rooshak-checkout-browser-v1',id,rev,decision,expiry),'hex')))
    return html('تأیید معتبر نیست.',403);
  const expires=Math.min(expiry,now+60);
  const body=new URLSearchParams({revision:rev,decision,expires:String(expires),signature:sign(cfg,access,'rooshak-checkout-approval-v1',id,rev,decision,expires)});
  try {
    const result=await upstream(cfg,access,id,body);
    if (!result.ok) return html(`<p>ثبت نتیجه تأیید نشد. درخواست جدید نسازید.</p><a href="/auth/checkout-approval?id=${esc(id)}">بررسی همین درخواست</a>`,result.status);
    return new Response(null,{status:303,headers:{...headers,Location:'/auth/checkout-approval?id='+id}});
  } catch { return html(`<p>نتیجه نامشخص است؛ درخواست جدید نسازید.</p><a href="/auth/checkout-approval?id=${esc(id)}">بررسی همین درخواست</a>`,503); }
}
