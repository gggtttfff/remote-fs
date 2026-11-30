# Windows installer for remote-fs.
#
#   irm https://github.com/gggtttfff/remote-fs/releases/latest/download/remote-fs-install.ps1 | iex
#
# Environment overrides:
#   REMOTE_FS_VERSION      release tag to install, default: latest
#   REMOTE_FS_INSTALL_DIR  target directory, default: $HOME\.local\bin
#
# NOTE: keep this file ASCII only. PowerShell 5.1 reads .ps1 as ANSI unless the
# file starts with a UTF-8 BOM, so non-ASCII text here would break parsing.

$ErrorActionPreference = "Stop"

$repository = "gggtttfff/remote-fs"
$version = if ($env:REMOTE_FS_VERSION) { $env:REMOTE_FS_VERSION } else { "latest" }
$installDir = if ($env:REMOTE_FS_INSTALL_DIR) { $env:REMOTE_FS_INSTALL_DIR } else { Join-Path $HOME ".local\bin" }

switch ($env:PROCESSOR_ARCHITECTURE) {
    "AMD64" { $architecture = "x64" }
    "ARM64" { $architecture = "arm64" }
    default { throw "Unsupported architecture: $env:PROCESSOR_ARCHITECTURE" }
}

if ($version -eq "latest") {
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$repository/releases/latest"
    $version = $release.tag_name
}

$asset = "remote-fs-windows-$architecture.zip"
$url = "https://github.com/$repository/releases/download/$version/$asset"
$work = Join-Path ([System.IO.Path]::GetTempPath()) ("remote-fs-" + [Guid]::NewGuid().ToString("N"))

try {
    New-Item -ItemType Directory -Path $work | Out-Null
    $archive = Join-Path $work $asset
    Write-Host "Downloading $asset ($version)"
    Invoke-WebRequest -Uri $url -OutFile $archive

    $output = Join-Path $work "out"
    Expand-Archive -Path $archive -DestinationPath $output -Force
    $source = Get-ChildItem -Path $output -Filter "RemoteFs.exe" | Select-Object -First 1
    if (-not $source) {
        throw "the archive does not contain RemoteFs.exe"
    }

    New-Item -ItemType Directory -Force -Path $installDir | Out-Null
    $target = Join-Path $installDir "remote-fs.exe"
    Copy-Item -Path $source.FullName -Destination $target -Force
    Write-Host "Installed remote-fs $version to $target"
    & $target version

    # 1.1 把安装目录写进用户 PATH，当前会话仍然用不到，重开终端才生效
    $userPath = [Environment]::GetEnvironmentVariable("Path", "User")
    if (-not $userPath) {
        $userPath = ""
    }
    $entries = $userPath.Split(";") | Where-Object { $_ }
    if (-not ($entries | Where-Object { $_.TrimEnd("\") -eq $installDir.TrimEnd("\") })) {
        $updated = (($entries + $installDir) -join ";")
        [Environment]::SetEnvironmentVariable("Path", $updated, "User")
        Write-Host "Added $installDir to the user PATH. Open a new terminal to use it."
    }
}
finally {
    Remove-Item -Path $work -Recurse -Force -ErrorAction SilentlyContinue
}
