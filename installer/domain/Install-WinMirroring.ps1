<#
    Сценарий входа для групповой политики (Конфигурация пользователя). Ставит WinMirroring тому, кто вошёл, один раз,
    сразу с сидом. Рядом со сценарием должны лежать WinMirroring-win-x64.msi и seed.json, либо укажите -Share.
    Прав администратора не нужно. Компьютер не перезагружается. Подробности: docs/DEPLOY-DOMAIN.md.
#>
param([string]$Share = $PSScriptRoot)

$exe = Join-Path $env:LOCALAPPDATA 'Programs\WinMirroring\WinMirroring.exe'
if (Test-Path -LiteralPath $exe) { return }                                   # уже стоит
if (Get-Process -Name WinMirroring -ErrorAction SilentlyContinue) { return }  # запущена другая копия: не вмешиваться

$msi = Join-Path $Share 'WinMirroring-win-x64.msi'
$seed = Join-Path $Share 'seed.json'
$log = Join-Path $env:TEMP 'WinMirroring-install.log'
$arguments = '/i "{0}" /qn /norestart REBOOT=ReallySuppress SEEDCONFIG="{1}" /l*v "{2}"' -f $msi, $seed, $log
$install = Start-Process -FilePath "$env:windir\System32\msiexec.exe" -ArgumentList $arguments -Wait -PassThru

# 3010: поставлено, занятый файл заменится при следующей обычной перезагрузке.
if ($install.ExitCode -in 0, 3010) {
    # Через проводник: сценарий входа у администратора идёт с полными правами, приложению они не нужны.
    # Не выйдет, не страшно: автозапуск поднимет приложение при следующем входе.
    Start-Process -FilePath "$env:windir\explorer.exe" -ArgumentList ('"{0}"' -f $exe)
}
