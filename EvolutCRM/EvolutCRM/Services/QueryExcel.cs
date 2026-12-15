using System.IO.Compression;
using System.Text;
using System.Xml;

namespace EvolutCRM.Services;

internal static class QueryExcel
{
    const string Ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    public static byte[] Gerar(EvolutVpnService.Grade grade,QueryComando q,EvolutVpnService.Catalogo catalogo){
        using var arquivo=new MemoryStream();
        using(var zip=new ZipArchive(arquivo,ZipArchiveMode.Create,true)){
            void Parte(string nome,string conteudo){
                using var w=new StreamWriter(zip.CreateEntry(nome).Open(),new UTF8Encoding(false));
                w.Write(conteudo);
            }
            Parte("[Content_Types].xml","""
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                  <Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                  <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                </Types>
                """);
            Parte("_rels/.rels","""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            Parte("xl/workbook.xml","""
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="Resultado" sheetId="1" r:id="rId1"/><sheet name="Consulta" sheetId="2" r:id="rId2"/></sheets>
                </workbook>
                """);
            Parte("xl/_rels/workbook.xml.rels","""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/>
                  <Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
                </Relationships>
                """);
            Parte("xl/styles.xml","""
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                <fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><color rgb="FFFFFFFF"/><sz val="11"/><name val="Calibri"/></font></fonts>
                <fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF156494"/><bgColor indexed="64"/></patternFill></fill></fills>
                <borders count="1"><border/></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                <cellXfs count="2"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFill="1" applyFont="1"/></cellXfs>
                <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>
                """);
            var numericas=q.Estrutura.Where(c=>c.Tabela==q.Tabela && (c.Tipo is "int" or "smallint" or "tinyint" or "bigint" or "decimal" or "numeric" or "money" or "smallmoney" or "float" or "real")).Select(c=>c.Nome).ToHashSet();
            void Planilha(int indice,string[] colunas,List<string[]> linhas){
                using var stream=zip.CreateEntry($"xl/worksheets/sheet{indice}.xml").Open();
                using var x=XmlWriter.Create(stream,new XmlWriterSettings{Encoding=new UTF8Encoding(false)});
                void Abrir(string nome)=>x.WriteStartElement(nome,Ns);
                void A(string nome,string valor)=>x.WriteAttributeString(nome,valor);
                void Fim()=>x.WriteEndElement();
                Abrir("worksheet");
                Abrir("sheetViews");Abrir("sheetView");A("workbookViewId","0");Abrir("pane");A("ySplit","1");A("topLeftCell","A2");A("state","frozen");Fim();Fim();Fim();
                Abrir("cols");
                for(int i=0;i<colunas.Length;i++){
                    Abrir("col");A("min",(i+1).ToString());A("max",(i+1).ToString());
                    A("width",Math.Clamp(linhas.Select(l=>l[i].Length).Append(colunas[i].Length+3).Max()+3,14,64).ToString());A("customWidth","1");Fim();
                }
                Fim();Abrir("sheetData");
                int linha=0;
                foreach(var l in linhas.Prepend(colunas)){
                    Abrir("row");A("r",(++linha).ToString());
                    for(int i=0;i<l.Length;i++){
                        string v=l[i];
                        Abrir("c");
                        if(linha==1)A("s","1");
                        if(indice==1&&linha>1&&numericas.Contains(colunas[i])&&v.Count(char.IsDigit)<=15&&
                            decimal.TryParse(v,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out _))
                            x.WriteElementString("v",Ns,v);
                        else{
                            // Texto literal inclusive quando o valor começa por '='.
                            A("t","inlineStr");Abrir("is");Abrir("t");x.WriteAttributeString("xml","space","http://www.w3.org/XML/1998/namespace","preserve");
                            x.WriteString(string.Concat(v.EnumerateRunes().Where(r=>r.Value>65535||XmlConvert.IsXmlChar((char)r.Value))));
                            Fim();Fim();
                        }
                        Fim();
                    }
                    Fim();
                }
                Fim();
                string ultima="";
                for(int n=colunas.Length;n>0;n=(n-1)/26)ultima=(char)('A'+(n-1)%26)+ultima;
                Abrir("autoFilter");A("ref","A1:"+ultima+linha);Fim();Fim();
            }
            Planilha(1,grade.Colunas,grade.Linhas);
            Planilha(2,["Consulta","Informação"],[
                ["Código do cliente",catalogo.Destino.Cliente.ToString()],["Banco",catalogo.Destino.Banco],["Tabela",q.Tabela],
                ["Linhas exportadas",grade.Linhas.Count.ToString()],["Limite de linhas",q.Limite.ToString()],
                ["Exibição",grade.Limitada?"Limite atingido ou textos abreviados. Refine os filtros.":"Resultado exibido no Help"]]);
        }
        return arquivo.ToArray();
    }
}
