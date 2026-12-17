using Dapper;
using Microsoft.Data.SqlClient;
using System.Text.Json;

sealed partial class Ponto {
    const string CamposPessoa="""
        SELECT Codigo,Nome,CONVERT(varchar(50),Cracha) Cracha,Horas,Inativo,CPF,Celular,DataNascimento,
            DataAdmissao,Endereco,NumeroEndereco,Complemento,Bairro,CEP,CodCidade,UF FROM dbo.Colaborador
        """;
    static async Task<IResult> Administrar(SqlConnection db,Sessao a,Pedido p,string acao,DateTime hoje){
        int codigo=p.Codigo;
        var dia=p.Inicio.Date;
        var fim=p.Fim.Date;
        var itens=new{a.Empresa,codigo,dia,inicio=dia,fim=fim.Year>=9999?fim:fim.AddDays(1)};
        switch(acao){
            case "pessoas":return Results.Ok(await db.QueryAsync("SELECT Codigo codigo,Nome nome,CONVERT(varchar(50),Cracha) cracha,ISNULL(Inativo,'N') inativo,Horas horas FROM dbo.Colaborador ORDER BY Nome"));
            case "pessoa":{
                var pessoa=await db.QuerySingleOrDefaultAsync<Pessoa>(CamposPessoa+" WHERE Codigo=@codigo",itens)??throw new Aviso("Cadastro não encontrado.");
                return Results.Ok(new{pessoa,versao=Versao(pessoa)});
            }
            case "salvar":return Results.Ok(await SalvarPessoa(db,a,p,hoje));
            case "dia":{
                if(codigo<1||dia.Year<1900||dia>hoje)throw new Aviso("Escolha uma pessoa e uma data válida.");
                var lista=(await db.QueryAsync<Dia>(LerDias,new{a.Empresa,codigo,inicio=dia,fim=dia.AddDays(1)})).ToList();
                if(lista.Count>1)throw new Aviso("Há duplicidade no dia. Confira o banco da empresa.");
                var horas=lista.SingleOrDefault()?.Horarios()??[];
                var ocorrencia=await db.QuerySingleOrDefaultAsync("SELECT Tipo tipo,Motivo motivo FROM dbo.EP_Ocorrencia WHERE Empresa=@Empresa AND Colaborador=@codigo AND Dia=@dia",itens);
                return Results.Ok(new{horas,versao=Versao(horas),ocorrencia});
            }
            case "ajustar":return Results.Ok(await Marcar(db,a,p,true));
            case "verescala":
                var atual=await db.QueryFirstOrDefaultAsync<Escala>("SELECT TOP(1) Inicio,Minutos FROM dbo.EP_Escala WHERE Empresa=@Empresa AND Colaborador=@codigo AND Inicio<=@dia ORDER BY Inicio DESC",itens);
                return Results.Ok(new{inicio=atual?.Inicio,minutos=atual?.Minutos});
            case "escala":case "ocorrencia":return Results.Ok(await Definir(db,a,p,acao));
            case "historico":
                Periodo(dia,fim);
                return Results.Ok(await db.QueryAsync("""
                    SELECT TOP(500) h.Instante instante,h.Dia dia,c.Nome nome,h.Autor autor,h.Tipo tipo,h.Antes antes,h.Depois depois,h.Motivo motivo
                    FROM dbo.EP_Historico h LEFT JOIN dbo.Colaborador c ON c.Codigo=h.Colaborador
                    WHERE h.Empresa=@Empresa AND (@codigo=0 OR h.Colaborador=@codigo) AND h.Dia>=@inicio AND h.Dia<@fim
                    ORDER BY h.Id DESC
                    """,itens));
            case "terminais":
                return Results.Ok(await db.QueryAsync("SELECT Id id,Nome nome,Criado criado FROM dbo.EP_Terminal WHERE Empresa=@Empresa AND Revogado IS NULL ORDER BY Criado DESC",itens));
            case "revogar":{
                using var tx=db.BeginTransaction();
                int n=await db.ExecuteAsync("UPDATE dbo.EP_Terminal SET Revogado=GETDATE() WHERE Id=@Evento AND Empresa=@Empresa AND Revogado IS NULL",new{p.Evento,a.Empresa},tx);
                if(n!=1)throw new Aviso("Terminal indisponível.");
                await Log(db,tx,a,0,hoje,"Revogação",p.Evento,"Revogado","",Guid.NewGuid());
                tx.Commit();return Results.Ok(new{atual=p.Evento==a.Id});
            }
            case "relatorio":case "excel":{
                var linhas=await Relatorio(db,a,p,hoje);
                if(acao=="relatorio")return Results.Ok(linhas);
                return Results.File(Excel.Exportar(Planilha(linhas)),"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet","Ponto-"+dia.ToString("yyyyMMdd")+".xlsx");
            }
            default:throw new Aviso("Operação desconhecida.");
        }
    }
    static async Task<object> SalvarPessoa(SqlConnection db,Sessao a,Pedido p,DateTime hoje){
        var x=p.Pessoa;
        x.Nome=Texto(x.Nome,100,2);x.Cracha=Texto(x.Cracha,40,1);
        string cpf=new string(Texto(x.CPF,20).Where(char.IsAsciiDigit).ToArray());
        if(cpf.Length!=11||cpf.Distinct().Count()==1||!Digito(cpf,9)||!Digito(cpf,10))throw new Aviso("Confira o CPF.");
        x.CPF=Convert.ToUInt64(cpf).ToString(@"000\.000\.000\-00");
        if(x.Inativo is not ("S" or "N")||Minutos(x.Horas)<0||x.Horas.Length!=5||x.DataAdmissao==null||x.DataNascimento==null||
            x.DataNascimento>x.DataAdmissao||x.DataNascimento.Value.Year<1900||x.CodCidade<0)throw new Aviso("Confira datas, carga horária e situação.");
        using var tx=db.BeginTransaction(System.Data.IsolationLevel.Serializable);
        await Trava(db,tx,"EP:cadastro");
        if(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Colaborador WHERE Codigo<>@Codigo AND (Cracha=@Cracha OR REPLACE(REPLACE(REPLACE(CPF,'.',''),'-',''),' ','')=@cpf)",new{x.Codigo,x.Cracha,cpf},tx)>0)
            throw new Aviso("O CPF ou crachá já está cadastrado.");
        var anterior=await db.QuerySingleOrDefaultAsync<Pessoa>(CamposPessoa+" WHERE Codigo=@Codigo",x,tx);
        if(x.Codigo!=0&&(anterior==null||Versao(anterior)!=p.Versao))throw new Aviso("Cadastro alterado. Reabra a ficha.");
        var args=new DynamicParameters(x);
        args.Add("autor",a.Nome);
        if(x.Codigo==0){
            x.Codigo=await db.ExecuteScalarAsync<int>("""
                INSERT dbo.Colaborador(Nome,Cracha,Horas,Inativo,CPF,Celular,DataNascimento,DataAdmissao,Endereco,NumeroEndereco,Complemento,Bairro,CEP,CodCidade,UF,UsuarioUltimaGravacao,DataHoraUltimaGravacao)
                OUTPUT INSERTED.Codigo
                VALUES(@Nome,@Cracha,@Horas,@Inativo,@CPF,@Celular,@DataNascimento,@DataAdmissao,@Endereco,@NumeroEndereco,@Complemento,@Bairro,@CEP,@CodCidade,@UF,@autor,GETDATE())
                """,args,tx);
        }else{
            await db.ExecuteAsync("""
                UPDATE dbo.Colaborador SET Nome=@Nome,Cracha=@Cracha,Horas=@Horas,Inativo=@Inativo,CPF=@CPF,Celular=@Celular,DataNascimento=@DataNascimento,
                DataAdmissao=@DataAdmissao,Endereco=@Endereco,NumeroEndereco=@NumeroEndereco,Complemento=@Complemento,Bairro=@Bairro,
                CEP=@CEP,CodCidade=@CodCidade,UF=@UF,UsuarioUltimaGravacao=@autor,DataHoraUltimaGravacao=GETDATE() WHERE Codigo=@Codigo
                """,args,tx);
        }
        await Log(db,tx,a,x.Codigo,hoje,"Cadastro",new{Inativo=anterior?.Inativo,Horas=anterior?.Horas},new{x.Inativo,x.Horas},"",Guid.NewGuid());
        tx.Commit();return new{codigo=x.Codigo};
    }
    static bool Digito(string cpf,int n){
        var resto=Enumerable.Range(0,n).Sum(i=>(cpf[i]-'0')*(n+1-i))*10%11;
        return resto%10==cpf[n]-'0';
    }
    static async Task<object> Definir(SqlConnection db,Sessao a,Pedido p,string acao){
        var dia=p.Inicio.Date;
        if(p.Codigo<=0||dia.Year<1900||dia.Year>2100)throw new Aviso("Informe colaborador e data.");
        var motivo=Texto(p.Motivo,400,5);
        using var tx=db.BeginTransaction(System.Data.IsolationLevel.Serializable);
        if(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Colaborador WHERE Codigo=@Codigo",p,tx)!=1)throw new Aviso("Colaborador não encontrado.");
        string antes,depois;
        if(acao=="escala"){
            if(p.Horas.Length!=7||p.Horas.Any(h=>Minutos(h)<0))throw new Aviso("Preencha os sete dias da semana.");
            depois=string.Join(",",p.Horas.Select(Minutos));
            var arg=new{a.Empresa,p.Codigo,dia,depois};
            antes=await db.ExecuteScalarAsync<string>("SELECT Minutos FROM dbo.EP_Escala WHERE Empresa=@Empresa AND Colaborador=@Codigo AND Inicio=@dia",arg,tx)??"";
            await db.ExecuteAsync("""
                UPDATE dbo.EP_Escala SET Minutos=@depois WHERE Empresa=@Empresa AND Colaborador=@Codigo AND Inicio=@dia;
                IF @@ROWCOUNT=0 INSERT dbo.EP_Escala(Empresa,Colaborador,Inicio,Minutos) VALUES(@Empresa,@Codigo,@dia,@depois)
                """,arg,tx);
        }else{
            if(p.Tipo is not ("" or "Folga" or "Feriado" or "Férias" or "Atestado" or "Abono" or "Falta"))throw new Aviso("Tipo inválido.");
            depois=p.Tipo;
            var arg=new{a.Empresa,p.Codigo,dia,depois,motivo};
            antes=await db.ExecuteScalarAsync<string>("SELECT Tipo FROM dbo.EP_Ocorrencia WHERE Empresa=@Empresa AND Colaborador=@Codigo AND Dia=@dia",arg,tx)??"";
            await db.ExecuteAsync("""
                DELETE FROM dbo.EP_Ocorrencia WHERE Empresa=@Empresa AND Colaborador=@Codigo AND Dia=@dia;
                IF @depois<>N'' INSERT dbo.EP_Ocorrencia(Empresa,Colaborador,Dia,Tipo,Motivo) VALUES(@Empresa,@Codigo,@dia,@depois,@motivo)
                """,arg,tx);
        }
        await Log(db,tx,a,p.Codigo,dia,acao,antes,depois,motivo,Guid.NewGuid());
        tx.Commit();return new{ok=true};
    }
}

