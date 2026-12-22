using iTextSharp.text;
using iTextSharp.text.pdf;
using System.Globalization;

namespace EvolutComercial.Services;

internal static class EstoquePdf {
    internal static byte[] Gerar(InventarioDia dados,string empresa,DateTime dia,string estado,CancellationToken ct){
        var br=CultureInfo.GetCultureInfo("pt-BR");
        using var ms=new MemoryStream();
        var doc=new Document(PageSize.A4,24,24,30,30);
        var writer=PdfWriter.GetInstance(doc,ms);
        writer.CloseStream=false;
        doc.Open();
        var papel=new BaseColor(255,255,255);
        var azul=new BaseColor(21,100,148);
        var leve=new BaseColor(230,247,249);
        var texto=new Font(Font.HELVETICA,8,Font.NORMAL,new BaseColor(18,50,74));
        var forte=new Font(Font.HELVETICA,8,Font.BOLD,azul);
        var branco=new Font(Font.HELVETICA,8,Font.BOLD,papel);
        var tabela=new PdfPTable(new float[]{10,39,12,12,12,15}){WidthPercentage=100,HeaderRows=3};
        PdfPCell Celula(string s,Font f,BaseColor cor,int alinhamento)=>new(new Phrase(s,f)){
            Padding=5,BackgroundColor=cor,Border=Rectangle.NO_BORDER,HorizontalAlignment=alinhamento
        };
        void Cabecalho(string s,Font f){
            var cel=Celula(s,f,papel,Element.ALIGN_LEFT);
            cel.Colspan=6;tabela.AddCell(cel);
        }
        Cabecalho("EvolutComercial   /   Estoque de um dia específico",new Font(Font.HELVETICA,14,Font.BOLD,azul));
        Cabecalho($"{empresa}   |   Data base {dia:dd/MM/yyyy}   |   Produtos: {estado}   |   {dados.Registros:N0} registros",forte);
        void Linha(Font fonte,BaseColor fundo,params string[] valores){
            for(int i=0;i<valores.Length;i++)tabela.AddCell(Celula(valores[i],fonte,fundo,i<2?Element.ALIGN_LEFT:Element.ALIGN_RIGHT));
        }
        Linha(branco,azul,"Código","Produto","Custo un.","Venda un.","Estoque","Custo total");
        string N(decimal x)=>x.ToString("N2",br);
        int i=0;
        foreach(var x in dados.Linhas){
            ct.ThrowIfCancellationRequested();
            Linha(texto,i++%2==0?papel:leve,x.Codigo.ToString(),x.Produto,N(x.Custo),N(x.Venda),x.Saldo.ToString("N3",br),N(x.Total));
            if(i%500==0 && i<dados.Linhas.Count){
                tabela.ElementComplete=false;doc.Add(tabela);tabela.FlushContent();
            }
        }
        Linha(branco,azul,"","Total",N(dados.Custo),N(dados.Venda),dados.Saldo.ToString("N3",br),N(dados.Total));
        tabela.ElementComplete=true;doc.Add(tabela);
        doc.Close();
        return ms.ToArray();
    }
}
