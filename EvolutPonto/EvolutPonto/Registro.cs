using Dapper;
using Microsoft.Data.SqlClient;
using System.Globalization;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

sealed class Pessoa {
    public int Codigo{get;set;}
    public string Nome{get;set;}="";
    public string Cracha{get;set;}="";
    public string Horas{get;set;}="";
    public string Inativo{get;set;}="N";
    public string CPF{get;set;}="";
    public string Celular{get;set;}="";
    public DateTime? DataNascimento{get;set;}
    public DateTime? DataAdmissao{get;set;}
    public string Endereco{get;set;}="";
    public string NumeroEndereco{get;set;}="";
    public string Complemento{get;set;}="";
    public string Bairro{get;set;}="";
    public string CEP{get;set;}="";
    public int CodCidade{get;set;}
    public string UF{get;set;}="";
}
sealed class Dia {
    public int Codigo{get;set;}
    public DateTime Data{get;set;}
    public string? E1{get;set;}
    public string? S1{get;set;}
    public string? E2{get;set;}
    public string? S2{get;set;}
    public string? E3{get;set;}
    public string? S3{get;set;}
    public string? Depois{get;set;}
    public int? Carga{get;set;}
    public string[] Horarios(){
        var h=new[]{E1,S1,E2,S2,E3,S3}.Select(v=>Ponto.Minutos(v) is int n && n>=0 ? Ponto.HM(n) : v?.Trim()??"").ToList();
        while(h.Count>0&&h[^1]=="")h.RemoveAt(h.Count-1);
        if(Depois!=null){
            string[] registrado=JsonSerializer.Deserialize<string[]>(Depois)??[];
            if(registrado.Length>6){
                if(!registrado.Take(6).SequenceEqual(h))throw new Aviso("Conflito entre os horários do desktop e do Web. Confira o histórico.");
                return registrado;
            }
        }
        return h.ToArray();
    }
}
sealed partial class Ponto {
    const string LerDias="""
        SELECT p.CodColaborador Codigo,CONVERT(date,p.DataPonto) Data,
          CONVERT(varchar(8),p.Entrada1,108) E1,CONVERT(varchar(8),p.Saida1,108) S1,
          CONVERT(varchar(8),p.Entrada2,108) E2,CONVERT(varchar(8),p.Saida2,108) S2,
          CONVERT(varchar(8),p.Entrada3,108) E3,CONVERT(varchar(8),p.Saida3,108) S3,h.Depois,h.Carga
        FROM dbo.Ponto p OUTER APPLY (
          SELECT TOP(1) Depois,Carga FROM dbo.EP_Historico
          WHERE Empresa=@Empresa AND Colaborador=p.CodColaborador AND Dia=CONVERT(date,p.DataPonto)
            AND Tipo IN ('Marcação','Ajuste') ORDER BY Id DESC
        ) h WHERE p.CodEmp=@Empresa AND p.DataPonto>=@inicio AND p.DataPonto<@fim
          AND (@codigo=0 OR p.CodColaborador=@codigo)
        """;
    internal static int Minutos(string? valor){
        if(TimeOnly.TryParseExact(valor?.Trim(),new[]{"HH:mm","H:mm","HH:mm:ss"},CultureInfo.InvariantCulture,DateTimeStyles.None,out var v))return v.Hour*60+v.Minute;
        return -1;
    }
    internal static string HM(int n)=> (n<0?"-":"")+$"{Math.Abs(n)/60:00}:{Math.Abs(n)%60:00}";
    internal static bool Ordem(string[] horas){
        int ant=-1;
        foreach(var h in horas){int n=Minutos(h);if(n<0||n<ant)return false;ant=n;}
        return true;
    }
    internal static string Versao(object dados)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(dados)));
    const string LogSql="""
        INSERT dbo.EP_Historico(Evento,Empresa,Colaborador,Dia,Terminal,Autor,Tipo,Antes,Depois,Motivo,Carga)
        VALUES(@evento,@Empresa,@codigo,@dia,@terminal,@autor,@tipo,@antes,@depois,@motivo,@carga)
        """;
    static Task Log(SqlConnection db,SqlTransaction tx,Sessao a,int codigo,DateTime dia,string tipo,object antes,object depois,string motivo,Guid evento,int? carga=null)
        =>db.ExecuteAsync(LogSql,new{evento,a.Empresa,codigo,dia,terminal=a.Id,autor=a.Nome,tipo,antes=JsonSerializer.Serialize(antes),depois=JsonSerializer.Serialize(depois),motivo,carga},tx);
    static async Task Trava(SqlConnection db,SqlTransaction tx,string chave){
        if(await db.ExecuteScalarAsync<int>("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@chave,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=4500; SELECT @r",new{chave},tx)<0)
            throw new Aviso("Há outra gravação em andamento. Tente novamente.");
    }
    static async Task<object> Marcar(SqlConnection db,Sessao a,Pedido p,bool ajuste){
        if(p.Evento==Guid.Empty)throw new Aviso("Identificação da operação ausente.");
        string cracha=ajuste?"":Texto(p.Cracha,50,1);
        using var tx=db.BeginTransaction(System.Data.IsolationLevel.Serializable);
        await Trava(db,tx,"EP:"+a.Empresa+":"+p.Evento);
        var anterior=await db.QuerySingleOrDefaultAsync("SELECT h.Colaborador,h.Depois,h.Dia,h.Tipo,c.Nome FROM dbo.EP_Historico h JOIN dbo.Colaborador c ON c.Codigo=h.Colaborador WHERE h.Evento=@Evento AND h.Terminal=@Id AND h.Empresa=@Empresa",new{p.Evento,a.Id,a.Empresa},tx);
        if(anterior!=null){
            if((string)anterior.Tipo!=(ajuste?"Ajuste":"Marcação"))throw new Aviso("Identificação repetida.");
            return Recibo((string)anterior.Nome,(DateTime)anterior.Dia,JsonSerializer.Deserialize<string[]>((string)anterior.Depois)!,p.Evento);
        }
        var pessoas=(await db.QueryAsync<Pessoa>("SELECT TOP(2) Codigo,Nome,Horas FROM dbo.Colaborador WHERE "+
            (ajuste?"Codigo=@Codigo":"CONVERT(varchar(50),Cracha)=@cracha AND ISNULL(Inativo,'N')='N'"),new{p.Codigo,cracha},tx)).ToList();
        if(pessoas.Count!=1)throw new Aviso("Crachá ou colaborador indisponível. Consulte a administração.");
        var pessoa=pessoas.Single();
        var codigo=pessoa.Codigo;
        await Trava(db,tx,"EP:dia:"+a.Empresa+":"+codigo);
        var agora=await db.ExecuteScalarAsync<DateTime>("SELECT GETDATE()",transaction:tx);
        var dia=ajuste?p.Inicio.Date:agora.Date;
        if(dia.Year<1900||dia>agora.Date)throw new Aviso("Confira a data do ajuste.");
        var dias=(await db.QueryAsync<Dia>(LerDias,new{a.Empresa,codigo,inicio=dia,fim=dia.AddDays(1)},tx)).ToList();
        if(dias.Count>1)throw new Aviso("Dia com lançamentos duplicados. Consulte a administração.");
        var atual=dias.SingleOrDefault();
        var antes=atual?.Horarios()??[];
        if(ajuste&&p.Versao!=Versao(antes))throw new Aviso("O dia mudou. Consulte novamente antes de ajustar.");
        var horas=ajuste?p.Horas:antes.Append(agora.ToString("HH:mm")).ToArray();
        if(!Ordem(horas)||horas.Any(x=>x.Length!=5))throw new Aviso("Confira os horários em ordem ou solicite um ajuste de ponto.");
        if(ajuste&&horas.SequenceEqual(antes))throw new Aviso("Os horários continuam iguais.");
        string motivo=ajuste?Texto(p.Motivo,400,5):"";
        string Campo(int i)=>horas.ElementAtOrDefault(i)??"";
        var args=new{a.Empresa,codigo,dia,fim=dia.AddDays(1),e1=Campo(0),s1=Campo(1),e2=Campo(2),s2=Campo(3),e3=Campo(4),s3=Campo(5)};
        const string inserir="INSERT dbo.Ponto(CodEmp,CodColaborador,DataPonto,Entrada1,Saida1,Entrada2,Saida2,Entrada3,Saida3) VALUES(@Empresa,@codigo,@dia,@e1,@s1,@e2,@s2,@e3,@s3)";
        const string atualizar="UPDATE dbo.Ponto SET Entrada1=@e1,Saida1=@s1,Entrada2=@e2,Saida2=@s2,Entrada3=@e3,Saida3=@s3 WHERE CodEmp=@Empresa AND CodColaborador=@codigo AND DataPonto>=@dia AND DataPonto<@fim";
        int total=await db.ExecuteScalarAsync<int>((atual==null?inserir:atualizar)+"; SELECT @@ROWCOUNT;",args,tx);
        if(total!=1)throw new Aviso("Não foi possível confirmar um único registro.");
        await Log(db,tx,a,codigo,dia,ajuste?"Ajuste":"Marcação",antes,horas,motivo,p.Evento,atual?.Carga??Minutos(pessoa.Horas));
        tx.Commit();
        return Recibo(pessoa.Nome,dia,horas,p.Evento);
    }
    static object Recibo(string nome,DateTime dia,string[] horas,Guid evento)=>new{nome,dia,evento,hora=horas.LastOrDefault(),
        movimento=(horas.Length%2==1?"Entrada ":"Saída ")+((horas.Length+1)/2)};
}

