using System.IO.Compression;
using System.Xml.Linq;
using EvolutTech.Comercial;
var hoje=new DateTime(2026,12,17);
var p=new Pessoa{Nome="Teste",Horas="08:00"};
var escala=new Escala{Minutos="0,480,480,480,480,480,0"};
Linha DiaTeste(Dia? registro=null,Escala? e=null,string tipo="",int dias=1)=>Ponto.Calcular(p,hoje.AddDays(-dias),hoje,registro,e,tipo);
void Testar(bool valido,string titulo){
 if(!valido)throw new Exception(titulo);
 Console.WriteLine("OK "+titulo);
}
var d=new Dia{E1="08:00:00",S1="12:00",E2="13:00",S2="17:15"};
Testar(DiaTeste(d) is {Total:495,Saldo:15},"Pares, segundos e saldo");
Testar(DiaTeste().Saldo==null,"Sem escala");
Testar(DiaTeste(null,escala).Saldo==-480,"Falta");
Testar(DiaTeste(null,escala,"Atestado").Previsto==0,"Abono");
Testar(DiaTeste(null,escala,"",4).Situacao=="Folga","Domingo");
Testar(DiaTeste(new Dia{E1="07:30"}).Situacao=="Incompleto","Incompleto");
Testar(DiaTeste(new Dia{E1="07:30"},dias:0).Situacao=="Em jornada","Em jornada");
Testar(DiaTeste(new Dia{E1="12:00",S1="08:00"}).Situacao=="Revisar","Fora de ordem");
d.E3="18:00";d.S3="19:00";
d.Depois="""["08:00","12:00","13:00","17:15","18:00","19:00","20:00","21:00"]""";
Testar(DiaTeste(d).Total==615,"Oito batidas");
d.E1="09:00";
try{DiaTeste(d);throw new Exception("Conflito");}catch(Aviso){Console.WriteLine("OK conflito");}
Testar(BancoLoja.Destino("10.100.1.29",49410,"UNIAO").Contains("49410"),"Porta explícita");
using var zip=new ZipArchive(new MemoryStream(Excel.Exportar([["=teste",12]])));
using var s=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
var xml=XDocument.Load(s);
Testar(xml.Descendants().Any(x=>x.Name.LocalName=="t"&&x.Value=="=teste")&&!xml.Descendants().Any(x=>x.Name.LocalName=="f"),"Excel texto literal");
Testar(typeof(Ponto).Assembly.GetManifestResourceStream("EvolutPonto.Estrutura.sql")!=null,"Estrutura SQL embutida");

Testar(Ponto.CodigoWindows("Operating system error 5: access denied")==5,"Windows inglês");
Testar(Ponto.CodigoWindows("Erro do sistema operacional 32") == 32,"Windows português");
Testar(Ponto.Diagnostico("consulta à central",5120,5).Contains("SQL 5120") && Ponto.Diagnostico("consulta à central",5120,5).Contains("Windows 5"),"SQL 5120");
