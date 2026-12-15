# Makes MatDrive's self-signed certificate for the sparse package of Windows 11's context menu (docs/DESIGN.md "Windows 11's context menu").
# Run it ONCE, yourself, in a normal PowerShell on your PC (no administrator needed):
#   powershell -ExecutionPolicy Bypass -File src\MatDriveShell\new-signing-certificate.ps1
# It
#   - makes a code-signing certificate "CN=Matthias Schmoldt" (RSA 3072, 10 years) – the subject must stay the Publisher of package/AppxManifest.xml,
#   - keeps a backup of it with its private key in %USERPROFILE%\.matdrive-signing (matdrive-signing.pfx + password.txt) – keep it safe: a new certificate
#     means every PC has to trust it again,
#   - writes the public part to src\MatDriveShell\MatDrive.cer (commit it: MatDrive carries it and asks Windows once to trust it),
#   - gives the CI the key as the secrets MATDRIVE_SIGNING_PFX and MATDRIVE_SIGNING_PASSWORD of Real-TTX/MatDriveDesktop (gh must be signed in),
#   - and takes the certificate out of the user's store again (only the backup keeps the key).
# Anybody with the key can sign packages that a PC trusting the certificate accepts: never put the .pfx or the password into the repository.

$ErrorActionPreference = 'Stop'
$folder = Join-Path $env:USERPROFILE '.matdrive-signing'
$pfx = Join-Path $folder 'matdrive-signing.pfx'
$passwordFile = Join-Path $folder 'password.txt'
$publicPart = Join-Path $PSScriptRoot 'MatDrive.cer'

if (Test-Path $pfx) { throw "$pfx exists already: use it (or move it away first)." }
New-Item -ItemType Directory -Force $folder | Out-Null

$certificate = New-SelfSignedCertificate -Type Custom -Subject 'CN=Matthias Schmoldt' -FriendlyName 'MatDrive (Paket-Signatur)' `
    -KeyUsage DigitalSignature -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy Exportable `
    -CertStoreLocation 'Cert:\CurrentUser\My' -NotAfter (Get-Date).AddYears(10) `
    -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')

$random = New-Object byte[] 24
[Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($random)
$password = [Convert]::ToBase64String($random)
Export-PfxCertificate -Cert $certificate -FilePath $pfx -Password (ConvertTo-SecureString $password -AsPlainText -Force) | Out-Null
[IO.File]::WriteAllText($passwordFile, $password)
Export-Certificate -Cert $certificate -FilePath $publicPart -Type CERT | Out-Null
Remove-Item "Cert:\CurrentUser\My\$($certificate.Thumbprint)" -DeleteKey

# --body, not a pipe: Windows PowerShell's pipe into a native program re-encodes the text (the runner then read a broken Base64).
gh secret set MATDRIVE_SIGNING_PFX --repo Real-TTX/MatDriveDesktop --body ([Convert]::ToBase64String([IO.File]::ReadAllBytes($pfx)))
gh secret set MATDRIVE_SIGNING_PASSWORD --repo Real-TTX/MatDriveDesktop --body $password

Write-Host "Zertifikat erstellt: $($certificate.Thumbprint), gültig bis $($certificate.NotAfter.ToString('dd.MM.yyyy'))"
Write-Host "Sicherung: $folder"
Write-Host "Öffentlicher Teil: $publicPart (bitte committen)"
Write-Host 'Secrets MATDRIVE_SIGNING_PFX und MATDRIVE_SIGNING_PASSWORD gesetzt.'
