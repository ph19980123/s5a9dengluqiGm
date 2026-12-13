<#
  S5A9 登录器 · 构建产物签名脚本
  用途：给 dotnet build / publish 出来的 exe 打上代码签名，避免本机安全软件（360 / 腾讯电脑管家 / Defender）
        以及 Windows Attachment Manager 对"未签名的全新 exe"弹「发布者无法验证 / 打开文件-安全警告」。

  证书：优先用证书库里 Subject 含 "S5A9" 的代码签名证书；
        找不到则从 -PfxPath 指定的 pfx 导入（口令取 -PfxPassword 或环境变量 S5A9_SIGN_PWD），
        再找不到就自签一张并写进本机受信任根 + 受信任发布者（仅本机有效，用于开发期；
        对外发行请换成正式代码签名证书）。

  用法：
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\sign.ps1 -Path .\publish\S5A9Launcher.exe
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\sign.ps1 -Path .\publish              # 目录下所有 exe
    $env:S5A9_SIGN_PFX = 'C:\path\to\codesign.pfx'; $env:S5A9_SIGN_PWD = '***'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Path,
    [string]$PfxPath = $env:S5A9_SIGN_PFX,
    [string]$PfxPassword = $env:S5A9_SIGN_PWD,
    [string]$TimestampServer = 'http://timestamp.digicert.com',
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'

function Write-Info([string]$msg) { if (-not $Quiet) { Write-Host "[sign] $msg" } }

# --- 1. 找证书 ---------------------------------------------------------------
$cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
        Where-Object { $_.Subject -like '*S5A9*' } |
        Sort-Object NotAfter -Descending | Select-Object -First 1

if (-not $cert) {
    if ([string]::IsNullOrWhiteSpace($PfxPath)) {
        # 仓库里不带任何 pfx；可用 -PfxPath 或环境变量 S5A9_SIGN_PFX 指向你自己的证书
        $PfxPath = Join-Path $PSScriptRoot '..\deploy\s5a9-codesign.pfx'
    }
    if ((Test-Path $PfxPath) -and -not [string]::IsNullOrEmpty($PfxPassword)) {
        Write-Info "从 pfx 导入证书: $PfxPath"
        $sec = ConvertTo-SecureString -String $PfxPassword -Force -AsPlainText
        $cert = Import-PfxCertificate -FilePath $PfxPath -CertStoreLocation Cert:\CurrentUser\My -Password $sec -Exportable -ErrorAction Stop
    }
}

if (-not $cert) {
    Write-Info '未找到证书，生成一张自签代码签名证书'
    $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=S5A9 Studio, O=S5A9, C=CN' `
        -KeyUsage DigitalSignature -KeySpec Signature -KeyExportPolicy Exportable `
        -KeyLength 2048 -KeyAlgorithm RSA -HashAlgorithm SHA256 `
        -NotAfter (Get-Date).AddYears(5) -CertStoreLocation Cert:\CurrentUser\My
    $cerTmp = Join-Path $env:TEMP 's5a9-codesign.cer'
    Export-Certificate -Cert $cert -FilePath $cerTmp | Out-Null
    foreach ($store in @('Cert:\LocalMachine\Root', 'Cert:\LocalMachine\TrustedPublisher')) {
        try { Import-Certificate -FilePath $cerTmp -CertStoreLocation $store | Out-Null } catch { Write-Info "导入 $store 失败（可能无管理员权限）: $($_.Exception.Message)" }
    }
    Remove-Item $cerTmp -Force -ErrorAction SilentlyContinue
    Write-Info "已生成并信任自签证书: $($cert.Thumbprint)"
}

# 确保本机信任（开发机免弹窗的关键）
foreach ($store in @('Cert:\LocalMachine\Root', 'Cert:\LocalMachine\TrustedPublisher')) {
    $exists = $null
    try { $exists = Get-ChildItem $store -ErrorAction Stop | Where-Object { $_.Thumbprint -eq $cert.Thumbprint } } catch { }
    if (-not $exists) {
        $cer = Join-Path $env:TEMP "s5a9-$($cert.Thumbprint).cer"
        Export-Certificate -Cert $cert -FilePath $cer | Out-Null
        try { Import-Certificate -FilePath $cer -CertStoreLocation $store | Out-Null; Write-Info "已导入信任存储 $store" } catch { Write-Info "导入 $store 失败: $($_.Exception.Message)" }
        Remove-Item $cer -Force -ErrorAction SilentlyContinue
    }
}

# --- 2. 收集目标文件 ---------------------------------------------------------
$targets = @()
if (Test-Path $Path -PathType Container) {
    $targets = Get-ChildItem $Path -Filter *.exe -File -Recurse | Select-Object -ExpandProperty FullName
} elseif (Test-Path $Path) {
    $targets = @((Resolve-Path $Path).Path)
} else {
    Write-Info "路径不存在，跳过: $Path"
    exit 0
}
if (-not $targets -or $targets.Count -eq 0) { Write-Info '没有可签名的 exe，跳过'; exit 0 }

# --- 3. 签名 ----------------------------------------------------------------
$fail = 0
foreach ($file in $targets) {
    # 已签名且有效的跳过（增量构建时省时间）
    $cur = Get-AuthenticodeSignature -FilePath $file -ErrorAction SilentlyContinue
    if ($cur -and $cur.Status -eq 'Valid' -and $cur.SignerCertificate -and $cur.SignerCertificate.Thumbprint -eq $cert.Thumbprint) {
        Write-Info "已签名，跳过: $(Split-Path $file -Leaf)"
        continue
    }

    try {
        $res = Set-AuthenticodeSignature -FilePath $file -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $TimestampServer -ErrorAction Stop
        if ($res.Status -ne 'Valid') {
            $res = Set-AuthenticodeSignature -FilePath $file -Certificate $cert -HashAlgorithm SHA256 -ErrorAction Stop
        }
        $check = Get-AuthenticodeSignature -FilePath $file
        if ($check.Status -eq 'Valid') {
            Write-Info "签名成功: $(Split-Path $file -Leaf)  签发者=[$($check.SignerCertificate.Subject)]"
        } else {
            $fail++
            Write-Info "签名后校验未通过: $file -> $($check.Status) $($check.StatusMessage)"
        }
    } catch {
        $fail++
        Write-Info "签名失败: $file -> $($_.Exception.Message)"
    }
}

if ($fail -gt 0) { exit 1 }
exit 0

# SIG # Begin signature block
# MIIcPgYJKoZIhvcNAQcCoIIcLzCCHCsCAQExDzANBglghkgBZQMEAgEFADB5Bgor
# BgEEAYI3AgEEoGswaTA0BgorBgEEAYI3AgEeMCYCAwEAAAQQH8w7YFlLCE63JNLG
# KX7zUQIBAAIBAAIBAAIBAAIBADAxMA0GCWCGSAFlAwQCAQUABCA+LENI0kRs6cws
# c93eRI8O2UIXGScUibXbOr+8bkRC5qCCFnIwggM0MIICHKADAgECAhAdofXSCEqP
# jEEJsg875llSMA0GCSqGSIb3DQEBCwUAMDIxCzAJBgNVBAYTAkNOMQ0wCwYDVQQK
# DARTNUE5MRQwEgYDVQQDDAtTNUE5IFN0dWRpbzAeFw0yNjEyMTAwOTA2NTRaFw0z
# MTEyMTAwOTE2NTNaMDIxCzAJBgNVBAYTAkNOMQ0wCwYDVQQKDARTNUE5MRQwEgYD
# VQQDDAtTNUE5IFN0dWRpbzCCASIwDQYJKoZIhvcNAQEBBQADggEPADCCAQoCggEB
# ALt+vGxrxbprBU9rgRgMQcAG5ISkg/4AshCgcP9ZVdxy3L79KQmrrVvnuUmvK3tR
# YqJ4dmRycFMy5Sn+X9B6BbHiAnPydlFaD+JJcc1NhiZPFjhJrVszi4zFl0Hd/oJz
# 6fZlehbqpk5tiabMVvGcvYRNE3txj0982e6gviYxFvpEd+pnbcxjpm5ucXSY2qcJ
# TRdiEGf2ChRI8/+uiOxcLjQak8fEQq2idGFanjSSjuKcILDteuD00cRk9RRWLnPr
# FY/Xxv6FmVjmf9VFfiBdexwlXIeX8vi2umkjbUQDGdVR4P9L/eCeUM5190z7DWsX
# yBsjNQ+S6vsZh0hr3cPIYcECAwEAAaNGMEQwDgYDVR0PAQH/BAQDAgeAMBMGA1Ud
# JQQMMAoGCCsGAQUFBwMDMB0GA1UdDgQWBBQtC31054JqL7WjqLKIppcdVzetnDAN
# BgkqhkiG9w0BAQsFAAOCAQEAD4O8NcZcuWT008snFfYH59KBWDnJTccVkOQxrQbE
# XhC8+/lzBbdj2A9LcCnIIXoAgoT1ie7EbjmgMPteBaRIuR8NC+HtiiGoA5jv9DIA
# 2WVjDJFK3iD13QlzRdPpJ2eV+tRegYh3j3t14tLFjja7Hh7xpoJKH3Pu2XujdmIZ
# 5mePi4qUf+dc4Z5VZ8pd86FhCB308bdfmg+DFwRD/0T2edQH7TJqA90ZZtW3dWiO
# RLTxpRi8O/OIdKqqCKG1+M0eQ1b3eCyqmP4Od7v+VV6aD/+zxihWa0Gt+MGsHUBF
# TXm4lXEFae841t5/OPcs703lSTxOiFa9etqCamJ8M02sOjCCBY0wggR1oAMCAQIC
# EA6bGI750C3n79tQ4ghAGFowDQYJKoZIhvcNAQEMBQAwZTELMAkGA1UEBhMCVVMx
# FTATBgNVBAoTDERpZ2lDZXJ0IEluYzEZMBcGA1UECxMQd3d3LmRpZ2ljZXJ0LmNv
# bTEkMCIGA1UEAxMbRGlnaUNlcnQgQXNzdXJlZCBJRCBSb290IENBMB4XDTIyMDgw
# MTAwMDAwMFoXDTMxMTEwOTIzNTk1OVowYjELMAkGA1UEBhMCVVMxFTATBgNVBAoT
# DERpZ2lDZXJ0IEluYzEZMBcGA1UECxMQd3d3LmRpZ2ljZXJ0LmNvbTEhMB8GA1UE
# AxMYRGlnaUNlcnQgVHJ1c3RlZCBSb290IEc0MIICIjANBgkqhkiG9w0BAQEFAAOC
# Ag8AMIICCgKCAgEAv+aQc2jeu+RdSjwwIjBpM+zCpyUuySE98orYWcLhKac9WKt2
# ms2uexuEDcQwH/MbpDgW61bGl20dq7J58soR0uRf1gU8Ug9SH8aeFaV+vp+pVxZZ
# VXKvaJNwwrK6dZlqczKU0RBEEC7fgvMHhOZ0O21x4i0MG+4g1ckgHWMpLc7sXk7I
# k/ghYZs06wXGXuxbGrzryc/NrDRAX7F6Zu53yEioZldXn1RYjgwrt0+nMNlW7sp7
# XeOtyU9e5TXnMcvak17cjo+A2raRmECQecN4x7axxLVqGDgDEI3Y1DekLgV9iPWC
# PhCRcKtVgkEy19sEcypukQF8IUzUvK4bA3VdeGbZOjFEmjNAvwjXWkmkwuapoGfd
# pCe8oU85tRFYF/ckXEaPZPfBaYh2mHY9WV1CdoeJl2l6SPDgohIbZpp0yt5LHucO
# Y67m1O+SkjqePdwA5EUlibaaRBkrfsCUtNJhbesz2cXfSwQAzH0clcOP9yGyshG3
# u3/y1YxwLEFgqrFjGESVGnZifvaAsPvoZKYz0YkH4b235kOkGLimdwHhD5QMIR2y
# VCkliWzlDlJRR3S+Jqy2QXXeeqxfjT/JvNNBERJb5RBQ6zHFynIWIgnffEx1P2Ps
# IV/EIFFrb7GrhotPwtZFX50g/KEexcCPorF+CiaZ9eRpL5gdLfXZqbId5RsCAwEA
# AaOCATowggE2MA8GA1UdEwEB/wQFMAMBAf8wHQYDVR0OBBYEFOzX44LScV1kTN8u
# Zz/nupiuHA9PMB8GA1UdIwQYMBaAFEXroq/0ksuCMS1Ri6enIZ3zbcgPMA4GA1Ud
# DwEB/wQEAwIBhjB5BggrBgEFBQcBAQRtMGswJAYIKwYBBQUHMAGGGGh0dHA6Ly9v
# Y3NwLmRpZ2ljZXJ0LmNvbTBDBggrBgEFBQcwAoY3aHR0cDovL2NhY2VydHMuZGln
# aWNlcnQuY29tL0RpZ2lDZXJ0QXNzdXJlZElEUm9vdENBLmNydDBFBgNVHR8EPjA8
# MDqgOKA2hjRodHRwOi8vY3JsMy5kaWdpY2VydC5jb20vRGlnaUNlcnRBc3N1cmVk
# SURSb290Q0EuY3JsMBEGA1UdIAQKMAgwBgYEVR0gADANBgkqhkiG9w0BAQwFAAOC
# AQEAcKC/Q1xV5zhfoKN0Gz22Ftf3v1cHvZqsoYcs7IVeqRq7IviHGmlUIu2kiHdt
# vRoU9BNKei8ttzjv9P+Aufih9/Jy3iS8UgPITtAq3votVs/59PesMHqai7Je1M/R
# Q0SbQyHrlnKhSLSZy51PpwYDE3cnRNTnf+hZqPC/Lwum6fI0POz3A8eHqNJMQBk1
# RmppVLC4oVaO7KTVPeix3P0c2PR3WlxUjG/voVA9/HYJaISfb8rbII01YBwCA8sg
# sKxYoA5AY8WYIsGyWfVVa88nq2x2zm8jLfR+cWojayL/ErhULSd+2DrZ8LaHlv1b
# 0VysGMNNn3O3AamfV6peKOK5lDCCBrQwggScoAMCAQICEA3HrFcF/yGZLkBDIgw6
# SYYwDQYJKoZIhvcNAQELBQAwYjELMAkGA1UEBhMCVVMxFTATBgNVBAoTDERpZ2lD
# ZXJ0IEluYzEZMBcGA1UECxMQd3d3LmRpZ2ljZXJ0LmNvbTEhMB8GA1UEAxMYRGln
# aUNlcnQgVHJ1c3RlZCBSb290IEc0MB4XDTI1MDUwNzAwMDAwMFoXDTM4MDExNDIz
# NTk1OVowaTELMAkGA1UEBhMCVVMxFzAVBgNVBAoTDkRpZ2lDZXJ0LCBJbmMuMUEw
# PwYDVQQDEzhEaWdpQ2VydCBUcnVzdGVkIEc0IFRpbWVTdGFtcGluZyBSU0E0MDk2
# IFNIQTI1NiAyMDI1IENBMTCCAiIwDQYJKoZIhvcNAQEBBQADggIPADCCAgoCggIB
# ALR4MdMKmEFyvjxGwBysddujRmh0tFEXnU2tjQ2UtZmWgyxU7UNqEY81FzJsQqr5
# G7A6c+Gh/qm8Xi4aPCOo2N8S9SLrC6Kbltqn7SWCWgzbNfiR+2fkHUiljNOqnIVD
# /gG3SYDEAd4dg2dDGpeZGKe+42DFUF0mR/vtLa4+gKPsYfwEu7EEbkC9+0F2w4QJ
# LVSTEG8yAR2CQWIM1iI5PHg62IVwxKSpO0XaF9DPfNBKS7Zazch8NF5vp7eaZ2CV
# NxpqumzTCNSOxm+SAWSuIr21Qomb+zzQWKhxKTVVgtmUPAW35xUUFREmDrMxSNlr
# /NsJyUXzdtFUUt4aS4CEeIY8y9IaaGBpPNXKFifinT7zL2gdFpBP9qh8SdLnEut/
# GcalNeJQ55IuwnKCgs+nrpuQNfVmUB5KlCX3ZA4x5HHKS+rqBvKWxdCyQEEGcbLe
# 1b8Aw4wJkhU1JrPsFfxW1gaou30yZ46t4Y9F20HHfIY4/6vHespYMQmUiote8lad
# jS/nJ0+k6MvqzfpzPDOy5y6gqztiT96Fv/9bH7mQyogxG9QEPHrPV6/7umw052Ak
# yiLA6tQbZl1KhBtTasySkuJDpsZGKdlsjg4u70EwgWbVRSX1Wd4+zoFpp4Ra+MlK
# M2baoD6x0VR4RjSpWM8o5a6D8bpfm4CLKczsG7ZrIGNTAgMBAAGjggFdMIIBWTAS
# BgNVHRMBAf8ECDAGAQH/AgEAMB0GA1UdDgQWBBTvb1NK6eQGfHrK4pBW9i/USezL
# TjAfBgNVHSMEGDAWgBTs1+OC0nFdZEzfLmc/57qYrhwPTzAOBgNVHQ8BAf8EBAMC
# AYYwEwYDVR0lBAwwCgYIKwYBBQUHAwgwdwYIKwYBBQUHAQEEazBpMCQGCCsGAQUF
# BzABhhhodHRwOi8vb2NzcC5kaWdpY2VydC5jb20wQQYIKwYBBQUHMAKGNWh0dHA6
# Ly9jYWNlcnRzLmRpZ2ljZXJ0LmNvbS9EaWdpQ2VydFRydXN0ZWRSb290RzQuY3J0
# MEMGA1UdHwQ8MDowOKA2oDSGMmh0dHA6Ly9jcmwzLmRpZ2ljZXJ0LmNvbS9EaWdp
# Q2VydFRydXN0ZWRSb290RzQuY3JsMCAGA1UdIAQZMBcwCAYGZ4EMAQQCMAsGCWCG
# SAGG/WwHATANBgkqhkiG9w0BAQsFAAOCAgEAF877FoAc/gc9EXZxML2+C8i1NKZ/
# zdCHxYgaMH9Pw5tcBnPw6O6FTGNpoV2V4wzSUGvI9NAzaoQk97frPBtIj+ZLzdp+
# yXdhOP4hCFATuNT+ReOPK0mCefSG+tXqGpYZ3essBS3q8nL2UwM+NMvEuBd/2vmd
# YxDCvwzJv2sRUoKEfJ+nN57mQfQXwcAEGCvRR2qKtntujB71WPYAgwPyWLKu6Rna
# ID/B0ba2H3LUiwDRAXx1Neq9ydOal95CHfmTnM4I+ZI2rVQfjXQA1WSjjf4J2a7j
# LzWGNqNX+DF0SQzHU0pTi4dBwp9nEC8EAqoxW6q17r0z0noDjs6+BFo+z7bKSBwZ
# XTRNivYuve3L2oiKNqetRHdqfMTCW/NmKLJ9M+MtucVGyOxiDf06VXxyKkOirv6o
# 02OoXN4bFzK0vlNMsvhlqgF2puE6FndlENSmE+9JGYxOGLS/D284NHNboDGcmWXf
# wXRy4kbu4QFhOm0xJuF2EZAOk5eCkhSxZON3rGlHqhpB/8MluDezooIs8CVnrpHM
# iD2wL40mm53+/j7tFaxYKIqL0Q4ssd8xHZnIn/7GELH3IdvG2XlM9q7WP/UwgOkw
# /HQtyRN62JK4S1C8uw3PdBunvAZapsiI5YKdvlarEvf8EA+8hcpSM9LHJmyrxaFt
# oza2zNaQ9k+5t1wwggbtMIIE1aADAgECAhAIT9wzT35FTtvDD4/5khg1MA0GCSqG
# SIb3DQEBCwUAMGkxCzAJBgNVBAYTAlVTMRcwFQYDVQQKEw5EaWdpQ2VydCwgSW5j
# LjFBMD8GA1UEAxM4RGlnaUNlcnQgVHJ1c3RlZCBHNCBUaW1lU3RhbXBpbmcgUlNB
# NDA5NiBTSEEyNTYgMjAyNSBDQTEwHhcNMjYwODA1MDAwMDAwWhcNMzcxMTA0MjM1
# OTU5WjBjMQswCQYDVQQGEwJVUzEXMBUGA1UEChMORGlnaUNlcnQsIEluYy4xOzA5
# BgNVBAMTMkRpZ2lDZXJ0IFNIQTI1NiBSU0E0MDk2IFRpbWVzdGFtcCBSZXNwb25k
# ZXIgMjAyNiAxMIICIjANBgkqhkiG9w0BAQEFAAOCAg8AMIICCgKCAgEAtnum8sn+
# zUr41JtMZbP9OMYw+HwJDpG5xkIu/lqcfNYmMX81YmsUiHLbh9ykpeWBGKTLhYBr
# AN9Tdg/QEzG32XcObmgIblnr0CoQ3WSAeDZ6nH6X6VkFyYkJw3QBJREwvm4UhLzS
# xmwPA7cFKRTEOMsmEEj6qJk/dqLEAL+oQYuOwE2UuiX1Vnul8YReIyWd4kgLn9gq
# 6LNXM0UplkR6jL/QHxmb6fMoGBJYbnaUI7XD6cKDpekK2SVMld4iDbzeHDtOaaxl
# dH5IxuNusQ69nd8/ZXEiB5Hbxj3RlK13cX1W4DlFXKdv/CEhM8Cj1vvlmvhNroyP
# dRGbbpBlgyf8Wdu5N6ByhFwURn0U6ozlPoxN22v+fviUhP+6DR547OZnpBMWDfei
# 1f5sVGwiiW/KQTWOK97g+4RJpPzPNV4VYMAwO2jM2Aty2QYPVmOQTJm0msuXnJrS
# bl2gf9JylpkJlWXqk1Q4LJsxz+TELoQCZIljbgvTJgoPU2R12ydv8i1UqL/adelA
# 0y7U9Pmmtbze9Xx3rtajC5SzQd1jgfwAwsa90v9YcSPdmeoyoBBA/27cCL237l5D
# TYYPDLQ4ON3OLTGWnvRb6jDrf/T75gMRfUzSLCBQfBusm9+mSWRlC/Df6S/e9Q8i
# 13CuhzOT2Jx+V/nlbXM4QoBwlUAhelwwJT0CAwEAAaOCAZUwggGRMAwGA1UdEwEB
# /wQCMAAwHQYDVR0OBBYEFBTJY4owLtRK+26U8+bjQH717M3iMB8GA1UdIwQYMBaA
# FO9vU0rp5AZ8esrikFb2L9RJ7MtOMA4GA1UdDwEB/wQEAwIHgDAWBgNVHSUBAf8E
# DDAKBggrBgEFBQcDCDCBlQYIKwYBBQUHAQEEgYgwgYUwJAYIKwYBBQUHMAGGGGh0
# dHA6Ly9vY3NwLmRpZ2ljZXJ0LmNvbTBdBggrBgEFBQcwAoZRaHR0cDovL2NhY2Vy
# dHMuZGlnaWNlcnQuY29tL0RpZ2lDZXJ0VHJ1c3RlZEc0VGltZVN0YW1waW5nUlNB
# NDA5NlNIQTI1NjIwMjVDQTEuY3J0MF8GA1UdHwRYMFYwVKBSoFCGTmh0dHA6Ly9j
# cmwzLmRpZ2ljZXJ0LmNvbS9EaWdpQ2VydFRydXN0ZWRHNFRpbWVTdGFtcGluZ1JT
# QTQwOTZTSEEyNTYyMDI1Q0ExLmNybDAgBgNVHSAEGTAXMAgGBmeBDAEEAjALBglg
# hkgBhv1sBwEwDQYJKoZIhvcNAQELBQADggIBAI3FOmEenVIK35msCYB+fShAsWvS
# YvLBItoNdAgQ2jIqrGsVsluXMJU/+mRebBc52s6lbKAvOVPXaizmKkMLLflEEKDZ
# Qx4CkS2t8aHPjkXha3hYZ010htFa3dhNgmalH5vuWvh3tTCf4frTS7gPtGc4Z/xa
# PhQ2AB1mR8eEe/WbH0RWHvVIl6VwQ3+g5FKNfN2N/DWJkf13w2H+2GfqEfbd35Ww
# 8CvoYBjLNIDTadcPWdgsjsiOaK/7EsKJgLjUNIVgvcaFOLLQ/GlrA+0ZHJoFUbOr
# 5SJN8zykPspXIXlpDJY/gqFUZRROeab9GVgmhbdOJcD/63RhxPahFUGbckRONqMe
# 6DYAv6/mOG0pWd3cPStsdcS7buj5DyniwRY8yooMH6ptx5vpP/pZzBPBeZD2U4Is
# thyxB5Jaa8qrOkB5z160TXiM5ADMspZ0TfD9MJoq0tFpFPssKRFhWeEDYPvcUuN7
# U7lvcdHl4ezQ3NT/7Ffs1sR1yh/LRbdZ3B3Vc6q2WmD8mDC0p9kzl2o73iVtS946
# IkEj7FkRsZGww1teYxERROC745xrtjvcw9ZyyUjHZWGRIpJeMNsPquCDf0fkyHtB
# +J4AiNZqCQk23rxh+KbpyMTNVKItJ5l92Svl20U9NbqMBOVYl1h54NEYLJq1/xHW
# FKPNK903zJZA9P2DMYIFIjCCBR4CAQEwRjAyMQswCQYDVQQGEwJDTjENMAsGA1UE
# CgwEUzVBOTEUMBIGA1UEAwwLUzVBOSBTdHVkaW8CEB2h9dIISo+MQQmyDzvmWVIw
# DQYJYIZIAWUDBAIBBQCggYQwGAYKKwYBBAGCNwIBDDEKMAigAoAAoQKAADAZBgkq
# hkiG9w0BCQMxDAYKKwYBBAGCNwIBBDAcBgorBgEEAYI3AgELMQ4wDAYKKwYBBAGC
# NwIBFTAvBgkqhkiG9w0BCQQxIgQg4qk9MIecbMKovGdxBb4xwnwT/roUvA1m77OM
# oIXlIpcwDQYJKoZIhvcNAQEBBQAEggEAjgAqtY+ikW9PvS9ndVS9383/fLw9y47x
# RUNimMIMT31hEQVmSKicrJwv8wRIq/DAlevyFIpqCHc0qtOFITmifYsi5KfRqp1A
# aE76kqnaTCOpyQSRbZL5vSNnrgjkzyPBkLPFkORZ/L0Aalapa8VpdvjjS4AEGvVt
# HG9Va+SsQa9HNeoV9lergK4179bR7EHYYod5teXeMIbCjny0ePivnZjpSfyKkBee
# HFk+uxyCF188rKwHKfJgQIOpb7S0O6dkg42H2USEM/ZHV6tKlOkf1dogLp8k3uW/
# ZihvL1b9AMn+bawjxtS4Arzgv5tyBMNAgdIx8fwV0nHSqzgM94BZT6GCAyYwggMi
# BgkqhkiG9w0BCQYxggMTMIIDDwIBATB9MGkxCzAJBgNVBAYTAlVTMRcwFQYDVQQK
# Ew5EaWdpQ2VydCwgSW5jLjFBMD8GA1UEAxM4RGlnaUNlcnQgVHJ1c3RlZCBHNCBU
# aW1lU3RhbXBpbmcgUlNBNDA5NiBTSEEyNTYgMjAyNSBDQTECEAhP3DNPfkVO28MP
# j/mSGDUwDQYJYIZIAWUDBAIBBQCgaTAYBgkqhkiG9w0BCQMxCwYJKoZIhvcNAQcB
# MBwGCSqGSIb3DQEJBTEPFw0yNjEyMTAwOTIzNTdaMC8GCSqGSIb3DQEJBDEiBCCb
# Ma/WBrJJsc5/7jt14k9l4+6mK/dz3t9XN2KTa97DUDANBgkqhkiG9w0BAQEFAASC
# AgATwXrRZC2vtH7hYZeiK1H4dqsRSHOOMmZao41IP0Kq6YsjA22b8e+z7Zf1xGFx
# LRlMEVwPUheOLn8MB7Es1ew+4g/vMQeTOSU1zT+b1oQh+URIo5jesgBGvq4yztGg
# 9zVZwfQzEqpCT2t2KnWo3X508e9ynXH6XxpoPgX9JUX/VqSTHPgE8cB84Lm0NvwM
# +M3dlfDmC3i+k27Cnw+LxOyVE1ttQpbaPkNk9TgWMcYjYputFJ4/M8Vi/ZW77Mva
# Ozlb8hJYXj3QFTLFk8J1LgGWTfiUeycfT+A4VYb+kO0H2AI9qDo8ltlbtVYSARxG
# bhZVJRJJPXSHj2L/WvKRM++BNCwTMCxaUjrQRbbO3Q1NaHLWPtWA+69yhoX+5xVd
# cRW80637uraA8xp0BzDsJipNhMkwNJa5BWqHOdkUBMZGuaTHuLXhTJA7GTuHOQR+
# DMp8P+NoskS4SleAGnv3lcMVX39rHqoYI4YfjcV3WIbnvo5rYvSPyLeTKFhm97cS
# 9M+8nKUMFgnUFGT2vrzti5V43KqeD0woJHGzcPnqoteGaU4bB3qPdHlv3ygGmNk1
# 51wpMZh2+8QeFXqoJhmq+3oCpEKQXAFikuuHv1A3Kc8eiGyhKETFanZH6cD8Z28b
# fVV4dcmf2ib3vt6ZH9iBc/X6nkwtkEm/GjEHfiBKfNHovg==
# SIG # End signature block
