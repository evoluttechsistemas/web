using Microsoft.Extensions.Caching.Memory;
namespace EvolutComercial.Services;

public sealed class LimiteLogin(IMemoryCache cache)
{
    readonly object trava=new();
    public bool Aceitar(string cnpj,string usuario)
    {
        var doc=UsuarioService.Documento(cnpj);
        if(doc==null || string.IsNullOrWhiteSpace(usuario) || usuario.Length>150) return false;
        lock(trava)
        {
            var minuto=DateTimeOffset.UtcNow.ToUnixTimeSeconds()/60;
            bool Contar(string nome,int limite)
            {
                var chave=$"tentativa:{minuto}:{nome}";
                var n=cache.Get<int>(chave);
                if(n>=limite) return false;
                cache.Set(chave,n+1,TimeSpan.FromMinutes(2));
                return true;
            }
            return Contar("global",600) && Contar(doc,120) && Contar(doc+":"+usuario.Trim().ToUpperInvariant(),10);
        }
    }
}
