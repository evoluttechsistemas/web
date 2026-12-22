'use strict';
window.addEventListener('pageshow',e=>{if(e.persisted)location.reload()});
const form=document.querySelector('#pesquisar'), campo=document.querySelector('#produto');
if(campo){
 const codigo=form.elements.Codigo,box=document.querySelector('#opcoes'),dica=document.querySelector('#dica');
 let timer,req,atual=-1,itens=[];
 function fechar(){
   clearTimeout(timer);req?.abort();atual=-1;box.hidden=true;campo.setAttribute('aria-expanded','false');campo.removeAttribute('aria-activedescendant');
 }
 function escolher(p){
   fechar();codigo.value=p.codigo;campo.value=p.nome;dica.textContent='Código '+p.codigo;
 }
 async function buscar(enviar){
   fechar();
   const termo=campo.value.trim();
   if(!termo)return;
   req=new AbortController();
   const dados=new FormData();
   dados.append('__RequestVerificationToken',form.elements.__RequestVerificationToken.value);
   dados.append('termo',termo);
   dica.textContent='Buscando…';
   try{
     const res=await fetch('?handler=Produtos',{method:'POST',body:dados,signal:req.signal});
     if(res.redirected||res.status===401){location.reload();return}
     if(!res.ok)throw Error(res.status===403?'Consulta sem permissão.':'Consulta indisponível. Tente de novo.');
     const lista=await res.json();
     if(campo.value.trim()!==termo)return;
     if(!lista.length){dica.textContent='Nenhum produto ativo encontrado.';return}
     if(enviar&&(lista.length===1||Number(termo)===lista[0].codigo)){
       escolher(lista[0]);form.requestSubmit();return;
     }
     itens=lista.slice(0,30);box.replaceChildren();
     dica.textContent=lista.length>30?'Primeiros 30 resultados. Refine a busca.':'Escolha o produto';
     itens.forEach((p,i)=>{
       const b=document.createElement('button');
       b.type='button';b.id='produto-'+i;b.setAttribute('role','option');b.tabIndex=-1;
       b.textContent=p.codigo+' · '+p.nome;b.onclick=()=>escolher(p);box.append(b);
     });
     box.hidden=false;campo.setAttribute('aria-expanded','true');
   }catch(e){if(e.name!=='AbortError')dica.textContent=e instanceof TypeError?'Verifique a conexão.':e.message}
 }
 campo.addEventListener('input',()=>{
   fechar();codigo.value='0';dica.textContent='';
   if(campo.value.trim())timer=setTimeout(()=>buscar(false),320);
 });
 campo.addEventListener('keydown',e=>{
   if(e.key==='Escape'||e.key==='Tab'){fechar();return}
   if(box.hidden)return;
   if(e.key==='Enter'&&atual>=0){e.preventDefault();escolher(itens[atual]);form.requestSubmit();return}
   if(!['ArrowDown','ArrowUp'].includes(e.key))return;
   e.preventDefault();
   atual=e.key==='ArrowDown'?(atual+1)%itens.length:(atual<=0?itens.length-1:atual-1);
   Array.from(box.children).forEach((b,i)=>b.setAttribute('aria-selected',String(i===atual)));
   campo.setAttribute('aria-activedescendant',box.children[atual].id);
   box.children[atual].scrollIntoView({block:'nearest'});
 });
 document.addEventListener('pointerdown',e=>{if(!e.target.closest('.produto'))fechar()});
 form.addEventListener('submit',e=>{
   if(Number(codigo.value)<=0){e.preventDefault();buscar(true)}
 });
}
form.addEventListener('submit',e=>{
 if(!e.defaultPrevented){
  const b=form.querySelector('[type=submit]');b.disabled=true;b.textContent='Consultando…';
 }
});
