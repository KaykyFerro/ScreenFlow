# Baixa o Wintun (driver de rede virtual, camada 3) da fonte oficial e deixa wintun.dll em third_party/wintun.
# Usado pelo CI e por quem compila localmente. Nada é aceito sem bater com o que foi conferido na fonte oficial:
#   1. o SHA-256 do .zip;
#   2. o SHA-256 do wintun.dll de 64 bits;
#   3. a assinatura Authenticode válida, do certificado da WireGuard LLC (impressão digital fixada abaixo).
# Se a fonte oficial publicar outra versão, este script falha de propósito: trocar de versão é uma decisão (e uma
# revisão dos hashes), não uma atualização silenciosa.
#
# Licença ("Prebuilt Binaries License", dentro do .zip): a DLL pode ser redistribuída só sem modificação, junto de um
# programa que a use apenas pela API permitida (wintun.h), e o LICENSE.txt tem de acompanhá-la. Os dois ficam em
# third_party/wintun e o csproj do app copia ambos para a pasta "wintun" do aplicativo publicado.
param(
    [string]$Destination = (Join-Path $PSScriptRoot "..\third_party\wintun")
)
$ErrorActionPreference = "Stop"

$version = "0.14.1"
$url = "https://www.wintun.net/builds/wintun-$version.zip"
$zipSha256 = "07C256185D6EE3652E09FA55C0B673E2624B565E02C4B9091C79CA7D2F24EF51"
$dllSha256 = "E5DA8447DC2C320EDC0FC52FA01885C103DE8C118481F683643CACC3220DAFCE"
$signerThumbprint = "DF98E075A012ED8C86FBCF14854B8F9555CB3D45"
$signerName = "WireGuard LLC"

$zip = Join-Path ([IO.Path]::GetTempPath()) "wintun-$version.zip"
Write-Host "Baixando $url ..."
Invoke-WebRequest -Uri $url -OutFile $zip -MaximumRetryCount 3 -RetryIntervalSec 5
$got = (Get-FileHash $zip -Algorithm SHA256).Hash
if ($got -ne $zipSha256) { throw "SHA-256 do wintun-$version.zip não confere (esperado $zipSha256, veio $got)." }

$extract = Join-Path ([IO.Path]::GetTempPath()) "wintun-extract"
if (Test-Path $extract) { Remove-Item $extract -Recurse -Force }
Expand-Archive $zip -DestinationPath $extract
$dll = Join-Path $extract "wintun\bin\amd64\wintun.dll"
$license = Join-Path $extract "wintun\LICENSE.txt"
if (-not (Test-Path $dll)) { throw "wintun\bin\amd64\wintun.dll não está no pacote." }
if (-not (Test-Path $license)) { throw "wintun\LICENSE.txt não está no pacote (a licença exige que ele acompanhe a DLL)." }

$got = (Get-FileHash $dll -Algorithm SHA256).Hash
if ($got -ne $dllSha256) { throw "SHA-256 do wintun.dll (amd64) não confere (esperado $dllSha256, veio $got)." }
$signature = Get-AuthenticodeSignature $dll
if ($signature.Status -ne "Valid") { throw "Assinatura do wintun.dll não é válida: $($signature.Status)." }
if ($signature.SignerCertificate.Thumbprint -ne $signerThumbprint) {
    throw "wintun.dll assinado por outro certificado ($($signature.SignerCertificate.Thumbprint))."
}

if (Test-Path $Destination) { Remove-Item $Destination -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $Destination "bin") | Out-Null
Copy-Item $dll (Join-Path $Destination "bin\wintun.dll")
Copy-Item $license (Join-Path $Destination "LICENSE.txt")
Set-Content (Join-Path $Destination "SOURCE.txt") "Wintun $version de https://www.wintun.net/ (SHA-256 do pacote $zipSha256; wintun.dll amd64 $dllSha256; assinado por $signerName, impressão digital $signerThumbprint)."
Write-Host "Wintun $version conferido (hash do pacote, hash da DLL e assinatura de $signerName)."
