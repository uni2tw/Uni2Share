using Microsoft.AspNetCore.Http;
using System.Threading.Tasks;
using WhatSearch.Core;
using WhatSearch.Services.Interfaces;

namespace WhatSearch.Middlewares
{
    public class UserAuthenticationMiddleware
    {
        public const string _AUTH_COOKIE_NAME = "WhatSearch_Auth";

        private readonly RequestDelegate _next;
        IUserService service = Ioc.Get<IUserService>();

        public UserAuthenticationMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        /// <summary>Authorization: Bearer 後面的 token；沒有這個標頭回傳 null</summary>
        public static string BearerToken(HttpContext context)
        {
            string h = context.Request.Headers["Authorization"].ToString();
            const string prefix = "Bearer ";
            if (h.StartsWith(prefix, System.StringComparison.OrdinalIgnoreCase) == false)
            {
                return null;
            }
            return h.Substring(prefix.Length).Trim();
        }

        static bool IsAgentForbidden(PathString path)
        {
            return path.StartsWithSegments("/admin", System.StringComparison.OrdinalIgnoreCase)
                || path.StartsWithSegments("/account", System.StringComparison.OrdinalIgnoreCase)
                || path.StartsWithSegments("/upload", System.StringComparison.OrdinalIgnoreCase);
        }

        public async Task Invoke(HttpContext context)
        {
            // 有帶 Authorization: Bearer 就只看它（AI 代理人用）；沒有才看 cookie（一般會員）
            string bearer = BearerToken(context);
            if (bearer != null)
            {
                service.SetIdentityByAgentToken(context, bearer);
            }
            else
            {
                string accessToken = context.Request.Cookies[_AUTH_COOKIE_NAME];
                service.SetIdentityByToken(context, accessToken);
            }
            // AI 代理人不能用後台管理、帳號（改名稱、改密碼）與上傳；其他前臺功能等同會員
            if (context.User.IsInRole(WhatSearch.Services.UserService.AgentRole) && IsAgentForbidden(context.Request.Path))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await _next(context);
        }
    }
}
