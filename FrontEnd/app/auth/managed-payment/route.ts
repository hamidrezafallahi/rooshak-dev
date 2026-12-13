import { createHash, createHmac, timingSafeEqual } from 'node:crypto';
import { cookies } from 'next/headers';
import { ACCESS_COOKIE } from '@lib/auth-cookies';

export const dynamic = 'force-dynamic';
export const runtime = 'nodejs';
const uuid = /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/;
const digest = /^[a-f0-9]{64}$/;
const headers = {
  'Cache-Control':'private, no-store', 'Referrer-Policy':'no-referrer',
  'Content-Security-Policy':"default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'",
  'X-Content-Type-Options':'nosniff', 'X-Frame-Options':'DENY',
};
function esc(value:unknown) {
  const map:Record<string,string> = {'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'};
  return String(value??'').replace(/[&<>"']/g,c=>map[c]??c);
}
function html(body:string,status=200) {
  return new Response(`<!doctype html><html lang="fa" dir="rtl"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>پرداخت سفارش روشاک</title><style>body{font:16px/1.8 system-ui,sans-serif;background:#f7f7f7;color:#222;margin:0}main{max-width:640px;margin:32px auto;padding:24px;background:white;border:1px solid #ddd;border-radius:12px}button{font:inherit;padding:12px 20px;margin:8px}code{overflow-wrap:anywhere;direction:ltr;unicode-bidi:isolate}</style><main><h1>پرداخت سفارش روشاک</h1>${body}</main></html>`,{status,headers:{...headers,'Content-Type':'text/html; charset=utf-8'}});
}
function config() {
  try {
    const issuer=new URL(process.env.CUSTOMER_OAUTH_ISSUER??'');
    const consent=new URL(process.env.CUSTOMER_OAUTH_CONSENT_ORIGIN??'');
    const secret=process.env.CUSTOMER_MANAGED_PAYMENT_SECRET??'';
    if (issuer.protocol!=='https:'||issuer.pathname!=='/api/service-identity/'||issuer.username||issuer.password||issuer.search||issuer.hash||
      consent.protocol!=='https:'||consent.pathname!=='/'||consent.username||consent.password||consent.search||consent.hash||
      Buffer.byteLength(secret)<32) return null;
    return {issuer,consent,secret,resource:issuer.origin+'/mcp/customer'};
  } catch {return null;}
}
type Config=NonNullable<ReturnType<typeof config>>;
type PaymentView={operationId:string;quoteRevision:string;orderId:number;orderState:string;paymentState:string|null;amountToman:string;amountRial:number|null;canStart:boolean;canVerify:boolean;reservationExpiresUnix:number|null;attemptId:string|null;profile:string};
function sign(cfg:Config,access:string,domain:string,id:string,revision:string,action:string,expires:number) {
  const hash=createHash('sha256').update(access).digest('hex');
  return createHmac('sha256',cfg.secret).update([domain,id,revision,action,String(expires),cfg.resource,hash].join('\n')).digest('hex');
}
function form(cfg:Config,access:string,v:PaymentView,action:string,label:string) {
  const now=Math.floor(Date.now()/1000);
  const expires=action==='start'?Math.min(now+300,v.reservationExpiresUnix??now):now+300;
  if(expires<=now)return '';
  const fields={id:v.operationId,revision:v.quoteRevision,action,expires:String(expires),ticket:sign(cfg,access,'rooshak-managed-payment-browser-v1',v.operationId,v.quoteRevision,action,expires)};
  return `<form method="post" action="/auth/managed-payment">${Object.entries(fields).map(([k,val])=>`<input type="hidden" name="${esc(k)}" value="${esc(val)}">`).join('')}<button type="submit">${esc(label)}</button></form>`;
}
async function upstream(cfg:Config,access:string,id:string,body?:URLSearchParams) {
  return fetch(new URL('/api/customer-oauth/managed-payment/'+id,cfg.issuer.origin),{
    method:body?'POST':'GET',headers:{Authorization:'Bearer '+access,...(body?{'Content-Type':'application/x-www-form-urlencoded'}:{})},
    body,cache:'no-store',redirect:'manual',signal:AbortSignal.timeout(45000),
  });
}
function login(){return html('<p>ابتدا در تب جداگانه وارد حساب روشاک شوید و این صفحه را دوباره بارگذاری کنید.</p><a href="/fa/register" target="_blank" rel="noopener noreferrer">ورود</a>',401);}
function reviewLink(id:string){return `<a href="/auth/managed-payment?id=${esc(id)}">بررسی همین پرداخت</a>`;}
function unknown(id:string,status=503){return html('<p>نتیجه پرداخت قطعی نیست. سفارش یا پرداخت جدید ایجاد نکنید؛ وضعیت همین درخواست را بررسی کنید.</p>'+reviewLink(id),status);}
export async function GET(req:Request) {
  const cfg=config();if(!cfg)return html('قابلیت فعال نیست.',404);
  const p=new URL(req.url).searchParams,id=p.get('id')??'';
  if([...p.keys()].length!==1||!uuid.test(id))return html('درخواست نامعتبر.',400);
  const access=(await cookies()).get(ACCESS_COOKIE)?.value;if(!access)return login();
  try{
    const response=await upstream(cfg,access,id);
    if(response.status===401)return login();
    if(!response.ok)return html('وضعیت پرداخت در دسترس نیست.',response.status);
    const v=await response.json() as PaymentView;
    if(v.operationId!==id||!digest.test(v.quoteRevision)||v.profile!=='sandbox')return html('پاسخ نامعتبر.',502);
    return html(`<p><strong>محیط آزمایشی زرین‌پال — پرداخت واقعی فعال نیست.</strong></p><p>شماره سفارش: ${esc(v.orderId)}</p><p>مبلغ: <strong>${esc(v.amountToman)} تومان</strong> (${esc(v.amountRial??'—')} ریال)</p><p>وضعیت سفارش: <code>${esc(v.orderState)}</code></p><p>وضعیت پرداخت: <code>${esc(v.paymentState??'not_started')}</code></p>${v.attemptId?`<p>شناسه پیگیری داخلی: <code>${esc(v.attemptId)}</code></p>`:''}${v.canStart?form(cfg,access,v,'start',v.paymentState==='awaiting_payment'?'ادامه همان پرداخت':'تأیید و انتقال به درگاه آزمایشی'):''}${v.canVerify?form(cfg,access,v,'verify','بررسی نتیجه از زرین‌پال'):''}${v.paymentState==='paid'?'<p>پرداخت توسط درگاه تأیید شده است.</p>':(!v.canStart&&!v.canVerify?'<p>پرداخت جدید آغاز نکنید. اگر نتیجه نامشخص است با پشتیبانی تماس بگیرید.</p>':'')}<p>${reviewLink(id)}</p><a href="/auth/checkout-approval?id=${esc(id)}">رسید سفارش</a>`);
  }catch{return unknown(id);}
}
async function readBounded(req:Request):Promise<string|null>{
  if(Number(req.headers.get('content-length')??'0')>4096||!req.body)return null;
  const reader=req.body.getReader(),decoder=new TextDecoder();
  let total=0,raw='';
  try{
    for(;;){const {done,value}=await reader.read();if(done)break;total+=value.byteLength;if(total>4096){await reader.cancel();return null;}raw+=decoder.decode(value,{stream:true});}
    return raw+decoder.decode();
  }finally{reader.releaseLock();}
}
export async function POST(req:Request){
  const cfg=config();if(!cfg)return html('قابلیت فعال نیست.',404);
  if(req.headers.get('origin')!==cfg.consent.origin||
    (req.headers.has('sec-fetch-site')&&req.headers.get('sec-fetch-site')!=='same-origin')||
    req.headers.get('content-type')?.split(';')[0].trim().toLowerCase()!=='application/x-www-form-urlencoded')
    return html('مبدأ نامعتبر.',403);
  const access=(await cookies()).get(ACCESS_COOKIE)?.value;if(!access)return login();
  const raw=await readBounded(req);if(raw===null)return html('درخواست نامعتبر.',413);
  const p=new URLSearchParams(raw);
  if([...p.keys()].length!==5||['id','revision','action','expires','ticket'].some(k=>p.getAll(k).length!==1))return html('درخواست نامعتبر.',400);
  const id=p.get('id')??'',revision=p.get('revision')??'',action=p.get('action')??'',ticket=p.get('ticket')??'',expiry=Number(p.get('expires'));
  const now=Math.floor(Date.now()/1000);
  if(!uuid.test(id)||!digest.test(revision)||!digest.test(ticket)||!['start','verify'].includes(action)||
    !Number.isSafeInteger(expiry)||expiry<=now||expiry>now+300||
    !timingSafeEqual(Buffer.from(ticket,'hex'),Buffer.from(sign(cfg,access,'rooshak-managed-payment-browser-v1',id,revision,action,expiry),'hex')))
    return html('تأیید معتبر نیست.',403);
  const expires=Math.min(expiry,now+60);
  const body=new URLSearchParams({revision,action,expires:String(expires),signature:sign(cfg,access,'rooshak-managed-payment-v1',id,revision,action,expires)});
  try{
    const response=await upstream(cfg,access,id,body);
    if(!response.ok)return unknown(id,response.status);
    const result=await response.json() as {operationId:string;state:string;paymentUrl?:string|null};
    if(result.operationId!==id)return unknown(id,502);
    if(result.paymentUrl){
      // Never follow a provider-supplied URL or an arbitrary upstream redirect.
      if(action!=='start'||result.state!=='awaiting_payment'||!/^https:\/\/sandbox\.zarinpal\.com\/pg\/StartPay\/S[A-Za-z0-9]{35}$/.test(result.paymentUrl))return unknown(id,502);
      return new Response(null,{status:303,headers:{...headers,Location:result.paymentUrl}});
    }
    return new Response(null,{status:303,headers:{...headers,Location:'/auth/managed-payment?id='+id}});
  }catch{return unknown(id);}
}
