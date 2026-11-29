param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'
# Azure/artifact-signing-action in release.yml installs this exact version earlier in the job.
Import-Module ArtifactSigning -RequiredVersion 0.1.8
Invoke-ArtifactSigning -Endpoint 'https://eus.codesigning.azure.net/' `
    -CodeSigningAccountName 'viberails' -CertificateProfileName 'viberails-signing' `
    -Files $Path -FileDigest SHA256 -TimestampRfc3161 'http://timestamp.acs.microsoft.com' `
    -TimestampDigest SHA256
if ((Get-AuthenticodeSignature -LiteralPath $Path).Status -ne 'Valid') {
    throw "Artifact Signing did not produce a valid signature: $Path"
}
