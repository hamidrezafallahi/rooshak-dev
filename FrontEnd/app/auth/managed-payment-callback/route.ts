// Zarinpal callback is untrusted browser navigation, never proof of payment.
// Strip provider parameters (including Authority and Status); verification loads the
// exact persisted authority and amount from the server after a human signed POST.
export const dynamic = 'force-dynamic';
export function GET(req:Request){
  const p=new URL(req.url).searchParams;
  const id=p.get('id')??'';
  const headers={'Cache-Control':'private, no-store','Referrer-Policy':'no-referrer','X-Content-Type-Options':'nosniff'};
  if(p.getAll('id').length!==1||!/^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/.test(id))
    return new Response('Invalid payment operation',{status:400,headers});
  return new Response(null,{status:303,headers:{...headers,Location:'/auth/managed-payment?id='+id}});
}
