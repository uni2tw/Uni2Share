using Microsoft.AspNetCore.Http;
using System;
using System.Threading.Tasks;
using WhatSearch.Core;
using WhatSearch.Services;

namespace WhatSearch.Middlewares
{
    /// <summary>
    /// 黑名單攔截：來源 IP 符合黑名單的連線直接斷線（不回任何內容，掃描器最不知道發生了什麼事，也最省資源）。
    /// 放在管線最前面，連靜態檔與異常請求偵測都不會碰到；本機（127.0.0.1、::1）永遠不擋。
    /// 來源 IP 的判斷和異常請求偵測一樣，放在信任的反向代理後面時採用 X-Forwarded-For
    /// </summary>
    public class BlacklistMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly IBlacklistService service = Ioc.Get<IBlacklistService>();

        public BlacklistMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        public async Task Invoke(HttpContext context)
        {
            bool blocked = false;
            try
            {
                if (service.Count > 0)
                {
                    AbnormalRequestConfig cfg = Ioc.GetConfig().Abnormal;
                    string ip = ClientIpResolver.Resolve(context, cfg == null ? null : cfg.TrustedProxies);
                    blocked = service.IsBlockedAndRecord(ip);
                }
            }
            catch (Exception)
            {
                // 判斷失敗就放行，不能因為黑名單壞掉讓整個站打不開
            }
            if (blocked)
            {
                context.Abort();
                return;
            }
            await _next(context);
        }
    }
}
