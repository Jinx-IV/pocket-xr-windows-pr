# Signs Pocket XR's own files in a built folder with the Certum open source certificate, and checks the result.
#   .\scripts\sign.ps1 -Folder dist\PocketXR-Windows-0.4.30 [-Thumbprint ABC...]
# First connect SimplySign Desktop with the code from the phone app: the certificate is only there while it is connected.
# The private key stays with Certum. This never sees a password or a code.
param(
    [Parameter(Mandatory)][string]$Folder,
    [string]$Thumbprint = "",
    [string]$TimestampServer = "http://time.certum.pl"
)
$ErrorActionPreference = "Stop"
$codeSigning = "1.3.6.1.5.5.7.3.3"

$certs = @(Get-ChildItem Cert:\CurrentUser\My | Where-Object {
    $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) -and $_.NotBefore -le (Get-Date) -and
    $_.EnhancedKeyUsageList.ObjectId -contains $codeSigning
})
if ($Thumbprint) {
    $certs = @($certs | Where-Object { $_.Thumbprint -eq ($Thumbprint -replace '\s', '') })
} else {
    $certs = @($certs | Where-Object { $_.Subject -like "*Open Source Developer*" })
}
if ($certs.Count -eq 0) { throw "No signing certificate found. Is SimplySign Desktop connected?" }
if ($certs.Count -gt 1) { throw "More than one signing certificate found. Pick one with -Thumbprint: $($certs.Thumbprint -join ', ')" }
$cert = $certs[0]
Write-Host "Signing as $($cert.Subject), valid until $($cert.NotAfter.ToString('yyyy-MM-dd'))"

# Only Pocket XR's own files. Files made by others keep their own signatures.
foreach ($name in "PocketXR.exe", "moonlight-pxr.dll") {
    $file = (Resolve-Path (Join-Path $Folder $name)).Path
    for ($try = 1; ; $try++) {
        $problem = ""
        try {
            Set-AuthenticodeSignature -FilePath $file -Certificate $cert -HashAlgorithm SHA256 -IncludeChain NotRoot `
                -TimestampServer $TimestampServer | Out-Null
        } catch { $problem = $_.Exception.Message }
        # Read it back from the file. Without a time stamp the signature would stop working when the certificate ends.
        $signature = Get-AuthenticodeSignature $file
        if ($signature.Status -eq "Valid" -and $signature.SignerCertificate.Thumbprint -eq $cert.Thumbprint -and
            $signature.TimeStamperCertificate) { break }
        if ($try -ge 3) { throw "$name is not signed properly: $($signature.Status) $($signature.StatusMessage) $problem" }
        Start-Sleep -Seconds 5
    }
    Write-Host "Signed and time stamped: $name"
}
