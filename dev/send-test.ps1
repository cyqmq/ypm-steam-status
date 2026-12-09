# 联调脚本：往桥接程序的回环 HTTP 端点发一条假状态（不登录 Steam 也能测通插件→桥接链路）。
# 本文件刻意只用 ASCII：中文用 \u 转义，避免 PowerShell 5.1 按本地代码页误读脚本导致 JSON 损坏。
# 用法：
#   .\dev\send-test.ps1          # 发"正在听：稻香 - 周杰伦"
#   .\dev\send-test.ps1 -Clear   # 发空状态（清除）
#   .\dev\send-test.ps1 -Port 47824 -Path status

param([switch]$Clear, [int]$Port = 47824, [string]$Path = "status")

$url = "http://127.0.0.1:$Port/$Path"

if ($Clear) {
  $json = '{"type":"status","playing":false,"track":null,"positionMs":0}'
} else {
  # 稻香 / 周杰伦 / 魔杰座
  $json = '{"type":"status","playing":true,"track":{"name":"\u7a3b\u9999","artist":"\u5468\u6770\u4f26","album":"\u9b54\u6770\u5ea7","durationMs":223000},"positionMs":50000}'
}

try {
  $r = Invoke-WebRequest -Uri $url -Method Post -Body $json -ContentType "text/plain; charset=utf-8" -UseBasicParsing
  Write-Output "已发送到 $url ，HTTP $($r.StatusCode)"
} catch {
  Write-Output "发送失败（桥接程序在运行吗？）: $($_.Exception.Message)"
}
