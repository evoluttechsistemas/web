using System.IO.Compression;
using System.Xml;
using System.Globalization;

namespace EvolutComercial.Services;

// Planilha Open XML com números reais e texto literal, inclusive para nomes iniciados por "=".
internal static class PlanilhaAbc
{
    internal static byte[] Exportar(Relatorio dados,Filtros f)
    {
        const string ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        using var ms=new MemoryStream();
        using(var zip=new ZipArchive(ms,ZipArchiveMode.Create,true)){
            void Parte(string caminho,string texto){
                using var s=new StreamWriter(zip.CreateEntry(caminho).Open());
                s.Write(texto);
            }
            Parte("[Content_Types].xml","""
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>
                """);
            Parte("_rels/.rels","""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="r1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>
                """);
            Parte("xl/workbook.xml","""
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="ABC de Vendas" sheetId="1" r:id="r1"/></sheets></workbook>
                """);
            Parte("xl/_rels/workbook.xml.rels","""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="r1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/></Relationships>
                """);
            using var x=XmlWriter.Create(zip.CreateEntry("xl/worksheets/sheet1.xml").Open(),new XmlWriterSettings{CloseOutput=true});
            x.WriteStartElement("worksheet",ns);
            x.WriteRaw("""<cols><col min="1" max="1" width="10" customWidth="1"/><col min="2" max="2" width="48" customWidth="1"/><col min="3" max="12" width="22" customWidth="1"/></cols>""");
            x.WriteStartElement("sheetData",ns);
            void Row(params object[] cells){
                x.WriteStartElement("row",ns);
                foreach(var c in cells){
                    x.WriteStartElement("c",ns);
                    if(c is string s){
                        x.WriteAttributeString("t","inlineStr");
                        x.WriteStartElement("is",ns);
                        x.WriteElementString("t",ns,new string(s.Where(k=>!char.IsControl(k)).ToArray()));
                        x.WriteEndElement();
                    }else x.WriteElementString("v",ns,Convert.ToString(c,CultureInfo.InvariantCulture));
                    x.WriteEndElement();
                }
                x.WriteEndElement();
            }
            Row("ABC",$"Vendas de {f.De:dd/MM/yyyy} a {f.Ate:dd/MM/yyyy}");
            Row(["Ind",Catalogo.Detalhes.Single(d=>d.Chave==f.Detalhe).Titulo,..AbcVendas.Colunas]);
            int i=0;
            foreach(var l in dados.Linhas) Row([++i,l.Nome,..l.Valores.Cast<object>()]);
            Row([i,"Total",..dados.Totais.Cast<object>()]);
            x.WriteEndElement();x.WriteEndElement();
        }
        return ms.ToArray();
    }
}
