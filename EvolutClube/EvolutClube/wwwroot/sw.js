"use strict";
// A vitrine sempre consulta a rede. Não armazenamos preços nem dados do cadastro.
self.addEventListener("install",e=>e.waitUntil(self.skipWaiting()));
self.addEventListener("activate",e=>e.waitUntil(self.clients.claim()));
self.addEventListener("fetch",e=>{
    if(e.request.mode==="navigate" && new URL(e.request.url).origin===self.location.origin)
        e.respondWith(fetch(e.request).catch(()=>new Response("Sem conexão. Reconecte-se e recarregue para consultar as ofertas atuais.",{headers:{"Content-Type":"text/plain; charset=utf-8"}})));
});
const valido=s=>typeof s==="string" && /^[a-z0-9][a-z0-9-]{0,59}$/.test(s);
self.addEventListener("push",e=>{
    let p={};
    try{p=e.data.json();}catch{}
    const slug=valido(p.slug)?p.slug:"";
    e.waitUntil(self.registration.showNotification(p.titulo||"EvolutClube",{
        body:p.texto||"Confira as ofertas do clube.",
        icon:slug?"/api/"+slug+"/icone/192.png":"/marca.svg",
        tag:"clube-"+slug+"-"+(p.lote||"oferta"),data:{slug}
    }));
});
self.addEventListener("notificationclick",e=>{
    e.notification.close();
    const slug=e.notification.data?.slug;
    const destino=new URL(valido(slug)?"/"+slug:"/",self.location.origin);
    e.waitUntil((async()=>{
        const abas=await self.clients.matchAll({type:"window",includeUncontrolled:true});
        for(const aba of abas) {
            if(new URL(aba.url).pathname===destino.pathname) {
                aba.postMessage({acao:"ofertas",slug});
                return aba.focus();
            }
        }
        return self.clients.openWindow(destino.href);
    })());
});