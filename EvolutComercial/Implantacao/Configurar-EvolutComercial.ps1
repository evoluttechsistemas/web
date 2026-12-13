#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$PoolHelp,
    [string]$PoolComercial='ComercialWEB',
    [switch]$DefinirSenhaPadrao,
    [string]$Help='C:\FTP\Site\Help\appsettings.json',
    [switch]$SomenteTestar
)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Security
if(!$PoolHelp){
    & "$env:windir\System32\inetsrv\appcmd.exe" list app
    $PoolHelp=Read-Host 'Nome do pool do Help no IIS'
}
if(!$PoolHelp.Trim() -or !$PoolComercial.Trim()){throw 'Informe os nomes dos pools do IIS.'}
function Obter-SidPool([string]$Nome){
    $conta=New-Object System.Security.Principal.NTAccount("IIS APPPOOL\$Nome")
    return $conta.Translate([System.Security.Principal.SecurityIdentifier]).Value
}
$sidHelp=Obter-SidPool $PoolHelp
$sidApp=Obter-SidPool $PoolComercial
$diretorio=Join-Path $env:ProgramData 'EvolutTech\EvolutComercial\Central'
function Proteger-Dados([string]$Valor){
    $bytes=[Text.Encoding]::UTF8.GetBytes($Valor)
    try{
        return ,([Security.Cryptography.ProtectedData]::Protect($bytes,$null,[Security.Cryptography.DataProtectionScope]::LocalMachine))
    }finally{[Array]::Clear($bytes,0,$bytes.Length)}
}
function Gravar-Dados([string]$Nome,[byte[]]$Dados){
    $alvo=Join-Path $diretorio ($Nome+'.dat')
    $temp=Join-Path $diretorio ([guid]::NewGuid().ToString('N')+'.tmp')
    [IO.File]::WriteAllBytes($temp,$Dados)
    if([IO.File]::Exists($alvo)){[IO.File]::Replace($temp,$alvo,[System.Management.Automation.Language.NullString]::Value)}
    else{[IO.File]::Move($temp,$alvo)}
}
$etapa='arquivo de configuração do Help'
try{
    $raw=[IO.File]::ReadAllText($Help)
    # Mantém as strings JSON intactas, inclusive URLs e barras escapadas.
    $limpo=[regex]::Replace($raw,'"(?:\\.|[^"\\])*"|//[^\r\n]*|/\*[\s\S]*?\*/',{param($m) if($m.Value.StartsWith('"')){return $m.Value};return ' '})
    $limpo=[regex]::Replace($limpo,'"(?:\\.|[^"\\])*"|,(?=\s*[}\]])',{param($m) if($m.Value -eq ','){return ''};return $m.Value})
    try{$json=$limpo|ConvertFrom-Json -ErrorAction Stop}catch{throw 'JSON inválido no appsettings do Help. Confira a sintaxe.'}
    $etapa='ConnectionStrings.Connection do Help'
    $central=New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $central.set_ConnectionString([string]$json.ConnectionStrings.Connection)
    if(!$central.InitialCatalog -or !$central.DataSource){throw 'Conexão do Help ausente.'}
    $central['Connect Timeout']=5
    $etapa='conexão administrativa do Help'
    $db=New-Object System.Data.SqlClient.SqlConnection($central.ConnectionString)
    try{
        $db.Open()
        $cmd=$db.CreateCommand()
        $cmd.CommandTimeout=10
        $cmd.CommandText="SELECT CASE WHEN OBJECT_ID('dbo.EvolutVPN_CentralEstado','V') IS NOT NULL THEN 1 ELSE 0 END"
        if([int]$cmd.ExecuteScalar() -ne 1){throw 'Banco incorreto ou instalação da central incompleta.'}
        Write-Host "Base do Help confirmada em $($central.InitialCatalog). Pools $PoolHelp e $PoolComercial."
        if($SomenteTestar){Write-Host 'Nenhuma alteração. Execute sem -SomenteTestar para concluir.';return}
        $lojaProtegida=$null
        if($DefinirSenhaPadrao){
        $senha=Read-Host 'Senha SQL do sa das lojas (entrada oculta)' -AsSecureString
        try {
            if($null -eq $senha -or $senha.Length -eq 0){throw 'Senha vazia.'}
            $cred=[System.Management.Automation.PSCredential]::new('sa',$senha)
            $lojaProtegida=Proteger-Dados ($cred.GetNetworkCredential().Password)
        }finally{if($null -ne $senha){$senha.Dispose()};$cred=$null}
        }
        $etapa='preparação da tabela do Help'
        $cmd.CommandText=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Banco-Help.sql') -Raw -Encoding UTF8
        $null=$cmd.ExecuteNonQuery()
        $cmd.CommandText="SELECT TOP (0) RedeId,DispositivoId,Cnpj,Banco,Porta,Instancia,Ativo,Versao,AlteracaoUtc FROM dbo.EvolutVPN_Comercial"
        $null=$cmd.ExecuteNonQuery()
    }finally{$db.Dispose()}
    $etapa='configuração protegida da central'
    $acl=New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true,$false)
    foreach($id in (@('S-1-5-18','S-1-5-32-544',$sidApp,$sidHelp)|Select-Object -Unique)){
        $identidade=New-Object Security.Principal.SecurityIdentifier($id)
        $direito=if($id -eq $sidApp -or $id -eq $sidHelp){'ReadAndExecute'}else{'FullControl'}
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identidade,$direito,'ContainerInherit,ObjectInherit','None','Allow'))
    }
    if(!(Test-Path -LiteralPath $diretorio)){
        if($PSVersionTable.PSEdition -eq 'Desktop'){
            $null=[IO.Directory]::CreateDirectory($diretorio,$acl)
        }else{
            [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($diretorio),$acl)
        }
    }
    if((Get-Item -LiteralPath $diretorio).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Pasta inválida.'}
    Set-Acl -LiteralPath $diretorio -AclObject $acl
    Gravar-Dados 'Help' (Proteger-Dados $central.ConnectionString)
    if($null -ne $lojaProtegida){Gravar-Dados 'Loja' $lojaProtegida}
    Write-Host 'Configuração geral salva. No Help, abra EvolutVPN > Servidor > Detalhes. Teste e salve o banco de cada loja.'
}catch{
    $causa=$_.Exception.GetBaseException()
    if($causa -is [System.Data.SqlClient.SqlException]){throw "Falha em $etapa. Código SQL $($causa.Number)."}
    if($_.Exception.Message -in @('JSON inválido no appsettings do Help. Confira a sintaxe.','Conexão do Help ausente.','Banco incorreto ou instalação da central incompleta.','Senha vazia.')){throw $_.Exception.Message}
    throw "Falha em $etapa. Verifique o arquivo, os pools e as permissões. Tipo $($causa.GetType().Name)."
}
