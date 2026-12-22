using SkiaSharp;
using Microsoft.Extensions.Caching.Memory;

internal static class Instalacao
{
    internal static IResult Manifesto(string slug, Loja loja)
    {
        string rota="/"+slug;
        return Results.Json(new {
            id=rota, name=loja.Nome+" · Clube",short_name=loja.Nome,
            start_url=rota,scope=rota,display="standalone",lang="pt-BR",
            background_color="#F0FEFD",theme_color="#156494",
            icons=new[]{192,512}.Select(n=>new {src=$"/api/{slug}/icone/{n}.png",
                sizes=$"{n}x{n}", type="image/png",purpose="any"})
        },contentType:"application/manifest+json");
    }

    internal static async Task<byte[]> Icone(Loja loja,Central central,int tamanho,
        IMemoryCache cache,bool demo,CancellationToken ct)
    {
        var chave=(loja,tamanho);
        if (cache.TryGetValue(chave,out byte[]? imagem) && imagem!=null) return imagem;
        byte[]? logo=null;
        if (!demo)
        {
            await using var cmd=await loja.Comando(central,ct);
            await using var db=cmd.Connection!;
            cmd.CommandText="""
                SELECT CONVERT(varbinary(max),Logo) FROM dbo.Empresa
                WHERE Codigo=@emp AND ISNULL(Inativo,'N')='N' AND @@SERVICENAME=@instancia
                AND REPLACE(REPLACE(REPLACE(REPLACE(CNPJ,'.',''),'/',''),'-',''),' ','')=@cnpj
                AND DATALENGTH(Logo) BETWEEN 1 AND 3145728
                """;
            logo=await cmd.ExecuteScalarAsync(ct) as byte[];
        }
        return cache.Set(chave,Renderizar(logo,tamanho),TimeSpan.FromMinutes(5));
    }

    internal static byte[] Renderizar(byte[]? logo,int tamanho)
    {
        using var bitmap=new SKBitmap(tamanho,tamanho);
        using var tela=new SKCanvas(bitmap);
        tela.Clear(SKColors.White);
        bool desenhado=false;
        if (logo is {Length:>0})
        {
            using var stream=new SKMemoryStream(logo);
            using var codec=SKCodec.Create(stream);
            if (codec!=null && (long)codec.Info.Width*codec.Info.Height<=16000000)
            {
                using var img=SKBitmap.Decode(codec);
                if(img!=null && img.Width>0 && img.Height>0)
                {
                    float escala=tamanho*.82f/Math.Max(img.Width,img.Height);
                    float largura=img.Width*escala, altura=img.Height*escala;
                    var destino=SKRect.Create((tamanho-largura)/2,(tamanho-altura)/2,largura,altura);
                    using var imagem=SKImage.FromBitmap(img);
                    tela.DrawImage(imagem,destino,new SKSamplingOptions(SKFilterMode.Linear,SKMipmapMode.Linear));
                    desenhado=true;
                }
            }
        }
        if(!desenhado)
        {
            tela.Scale(tamanho/60f);
            using var tinta=new SKPaint { IsAntialias=true,Color=SKColor.Parse("#0196AA") };
            using var sacola=SKPath.ParseSvgPathData("M13 22h34l3 25H10z");
            tela.DrawPath(sacola,tinta);
            tinta.Style=SKPaintStyle.Stroke;
            tinta.StrokeCap=SKStrokeCap.Round;
            tinta.StrokeJoin=SKStrokeJoin.Round;
            tinta.StrokeWidth=4;
            tinta.Color=SKColor.Parse("#156494");
            using var alca=SKPath.ParseSvgPathData("M21 24v-5a9 9 0 0 1 18 0v5");
            tela.DrawPath(alca,tinta);
            tinta.Color=SKColors.White;
            using var check=SKPath.ParseSvgPathData("m22 34 6 6 11-11");
            tela.DrawPath(check,tinta);
        }
        tela.Flush();
        using var png=bitmap.Encode(SKEncodedImageFormat.Png,100);
        return png.ToArray();
    }
}