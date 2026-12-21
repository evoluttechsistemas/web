using Microsoft.Data.SqlClient;
using System.Net;
using System.Security.Cryptography;
using System.Text;

// Mantém o contexto DPAPI original para ler as credenciais do Help.

internal static class BancoLoja
{
    internal static bool Valido(string ip,string banco,int porta)
    {
        if(!IPAddress.TryParse(ip,out var a) || a.ToString()!=ip) return false;
        var b=a.GetAddressBytes();
        return b.Length==4 && b[0]==10 && b[1]==100 && b[2]>0 && b[3] is >0 and <255 &&
            porta is >=1 and <=65535 && banco.Length is >=1 and <=128 && banco.Trim()==banco &&
            !banco.Any(char.IsControl) && !new[]{"master","msdb","model","tempdb"}.Contains(banco,StringComparer.OrdinalIgnoreCase);
    }

    internal static string Ler(string nome)
    {
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        string arquivo=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "EvolutTech","EvolutComercial","Central",nome+".dat");
        byte[] dados=ProtectedData.Unprotect(File.ReadAllBytes(arquivo),null,DataProtectionScope.LocalMachine);
        try {return Encoding.UTF8.GetString(dados);}
        finally {CryptographicOperations.ZeroMemory(dados);}
    }

    private static byte[] Contexto(int id)=>Encoding.UTF8.GetBytes("EvolutComercial:Loja:"+id);
    internal static byte[] Proteger(string senha,int id)
    {
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        byte[] bytes=Encoding.UTF8.GetBytes(senha);
        try {return ProtectedData.Protect(bytes,Contexto(id),DataProtectionScope.LocalMachine);}
        finally {CryptographicOperations.ZeroMemory(bytes);}
    }
    private static string AbrirSenha(byte[]? cifra,int id)
    {
        if(cifra==null) return Ler("Loja");
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        byte[] bytes=ProtectedData.Unprotect(cifra,Contexto(id),DataProtectionScope.LocalMachine);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    internal static bool InstanciaValida(string nome) =>
        nome.Length <= 16 && nome.All(c => char.IsLetterOrDigit(c) || c is '_' or '$' or '#');

    internal static string Destino(string ip, int porta, string instancia)
    {
        if (!InstanciaValida(instancia)) throw new InvalidOperationException("Nome de instância inválido.");
        // As configurações anteriores usam 1433 como padrão para a descoberta pelo SQL Browser.
        return porta != 1433 || instancia.Length == 0 || instancia.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase)
            ? "tcp:" + ip + "," + porta
            : "tcp:" + ip + "\\" + instancia;
    }

    internal static SqlConnection Criar(string ip,string banco,int porta,int id,byte[]? cifra,string instancia,string? usuario,string? senha)
    {
        if(!Valido(ip,banco,porta)) throw new InvalidOperationException();
        var b=new SqlConnectionStringBuilder{
            DataSource=Destino(ip,porta,instancia),InitialCatalog=banco,UserID=usuario ?? "sa",
            Password=senha ?? AbrirSenha(cifra,id),PersistSecurityInfo=false,ConnectTimeout=5,
            ConnectRetryCount=0,Pooling=false,ApplicationName="EvolutClube",
            Encrypt=SqlConnectionEncryptOption.Optional
        };
        return new SqlConnection(b.ConnectionString);
    }
}


