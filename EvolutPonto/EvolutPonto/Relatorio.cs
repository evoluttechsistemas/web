using Dapper;
using Microsoft.Data.SqlClient;

sealed record Linha(int Codigo,string Nome,DateTime Dia,string[] Horas,string Situacao,string Ocorrencia,int Previsto,int Total,int? Saldo);
sealed class Escala { public int Codigo{get;set;} public DateTime Inicio{get;set;} public string Minutos{get;set;}=""; }
sealed class Ocorrencia {public int Codigo{get;set;} public DateTime Dia{get;set;} public string Tipo{get;set;}="";}
sealed partial class Ponto {
    static void Periodo(DateTime inicio,DateTime fim){
        if(inicio.Year<1900||fim.Year>2100||inicio>fim||(fim-inicio).Days>365)throw new Aviso("Selecione um período de até 366 dias.");
    }
    internal static Linha Calcular(Pessoa pessoa,DateTime dia,DateTime hoje,Dia? registro,Escala? escala,string tipo){
        string[] h=registro?.Horarios()??[];
        int previsto=Math.Max(0,registro?.Carga??Minutos(pessoa.Horas));
        if(escala!=null)previsto=int.Parse(escala.Minutos.Split(',')[(int)dia.DayOfWeek]);
        if(tipo!=""&&tipo!="Falta")previsto=0;
        int total=0;
        bool ok=Ordem(h);
        if(ok)for(int i=1;i<h.Length;i+=2)total+=Minutos(h[i])-Minutos(h[i-1]);
        string situacao=!ok?"Revisar":h.Length==0?(tipo!=""?tipo:previsto==0&&escala!=null?"Folga":dia<hoje&&escala!=null?"Falta":"Sem marcação"):
            h.Length%2==1?(dia==hoje?"Em jornada":"Incompleto"):"Registrado";
        int? saldo=ok&&h.Length%2==0&&(h.Length>0||situacao=="Falta")?total-previsto:null;
        return new(pessoa.Codigo,pessoa.Nome,dia,h,situacao,tipo,previsto,total,saldo);
    }
    static async Task<List<Linha>> Relatorio(SqlConnection db,Sessao a,Pedido p,DateTime hoje){
        var inicio=p.Inicio.Date;
        Periodo(inicio,p.Fim.Date);
        var fim=p.Fim.Date.AddDays(1);
        var args=new{a.Empresa,p.Codigo,inicio,fim,hoje};
        using var dados=await db.QueryMultipleAsync("""
            SELECT Codigo,Nome,Horas,DataAdmissao,Inativo FROM dbo.Colaborador
            WHERE (@Codigo=0 OR Codigo=@Codigo) AND (ISNULL(Inativo,'N')<>'S' OR @Codigo>0 OR EXISTS
            (SELECT 1 FROM dbo.Ponto WHERE CodEmp=@Empresa AND CodColaborador=Colaborador.Codigo AND DataPonto>=@inicio AND DataPonto<@fim)) ORDER BY Nome;
            SELECT Colaborador Codigo,Inicio,Minutos FROM dbo.EP_Escala WHERE Empresa=@Empresa AND (@Codigo=0 OR Colaborador=@Codigo) AND Inicio<@fim ORDER BY Inicio DESC;
            SELECT Colaborador Codigo,Dia,Tipo FROM dbo.EP_Ocorrencia WHERE Empresa=@Empresa AND (@Codigo=0 OR Colaborador=@Codigo) AND Dia>=@inicio AND Dia<@fim;
            """+Environment.NewLine+LerDias,args,commandTimeout:18);
        var pessoas=(await dados.ReadAsync<Pessoa>()).ToList();
        if(pessoas.Count*(fim-inicio).Days>30000)throw new Aviso("Escolha um período menor ou filtre por colaborador.");
        var escalas=(await dados.ReadAsync<Escala>()).ToLookup(x=>x.Codigo);
        var eventos=(await dados.ReadAsync<Ocorrencia>()).ToDictionary(x=>(x.Codigo,x.Dia));
        var registros=(await dados.ReadAsync<Dia>()).ToLookup(x=>(x.Codigo,x.Data));
        var linhas=new List<Linha>();
        foreach(var pessoa in pessoas)
        for(var dia=inicio;dia<fim;dia=dia.AddDays(1)){
            var k=(pessoa.Codigo,dia);
            var dias=registros[k].ToArray();
            if(dias.Length>1)throw new Aviso($"Registro duplicado de {pessoa.Nome} em {dia:dd/MM/yyyy}. Confira no sistema local.");
            if(dias.Length==0&&(dia<pessoa.DataAdmissao?.Date||pessoa.Inativo=="S"))continue;
            var linha=Calcular(pessoa,dia,hoje,dias.FirstOrDefault(),escalas[pessoa.Codigo].FirstOrDefault(e=>e.Inicio<=dia),eventos.GetValueOrDefault(k)?.Tipo??"");
            if(p.Tipo switch{
                ""=>true,"pendentes"=>linha.Situacao is "Falta" or "Sem marcação" or "Incompleto" or "Revisar",
                "positivas"=>linha.Saldo>0,"negativas"=>linha.Saldo<0,"ocorrencias"=>linha.Ocorrencia!="",
                _=>linha.Situacao==p.Tipo
            })linhas.Add(linha);
        }
        return linhas;
    }
    static IEnumerable<object[]> Planilha(List<Linha> linhas){
        yield return ["Data","Colaborador","Código","Registros","Situação","Ocorrência","Previsto","Trabalhado","Excedente","Faltante","Saldo","Saldo (min)"];
        foreach(var l in linhas)yield return [l.Dia.ToString("dd/MM/yyyy"),l.Nome,l.Codigo,string.Join(" • ",l.Horas),l.Situacao,l.Ocorrencia,HM(l.Previsto),HM(l.Total),
            HM(Math.Max(0,l.Saldo??0)),HM(Math.Max(0,-l.Saldo??0)),l.Saldo.HasValue?HM(l.Saldo.Value):"—",(object?)l.Saldo??""];
        yield return ["Total","","","","","",HM(linhas.Sum(l=>l.Previsto)),HM(linhas.Sum(l=>l.Total)),HM(linhas.Sum(l=>Math.Max(0,l.Saldo??0))),HM(linhas.Sum(l=>Math.Max(0,-l.Saldo??0))),HM(linhas.Sum(l=>l.Saldo??0)),linhas.Sum(l=>l.Saldo??0)];
    }
}
