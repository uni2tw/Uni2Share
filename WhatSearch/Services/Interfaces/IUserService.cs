using Microsoft.AspNetCore.Http;
using System.Collections.Generic;
using WhatSearch.Models;

namespace WhatSearch.Services.Interfaces
{
    public interface IUserService
    {
        void SetIdentityByToken(HttpContext context, string accessToken);
        bool SaveMember(Member mem, out string accessToken);
        void UpdateMember(string name);
        void UpdateMemberStatus(string name, MemberStatus status);
        /// <summary>設定身分（管理者／會員／待啟用）；找不到會員回傳 false</summary>
        bool UpdateMemberRole(string name, MemberRole role);
        /// <summary>管理者重設密碼：存成雜湊；不會更換存取權杖（對方已登入的裝置不受影響）。找不到會員回傳 false</summary>
        bool ResetPassword(string name, string newPassword);
        /// <summary>使用者自己改顯示名稱（去掉前後空白，1～20 個字，不能含控制字元）；失敗時 message 是原因</summary>
        bool UpdateDisplayName(string name, string displayName, out string displayNameSaved, out string message);
        /// <summary>
        /// 使用者自己改密碼：要先通過舊密碼驗證，成功後換新的存取權杖（其他裝置的登入會失效），
        /// 並發新的 cookie 給目前這台裝置（所以這台不會被登出）。
        /// </summary>
        bool ChangePassword(HttpResponse response, string name, string oldPassword, string newPassword, int cookieDays, out string message);
        void ForceLogin(HttpResponse response, string accessToken, int cookieDays);
        Member GetMember(string name);
        List<Member> GetMembers();
        bool Register(string name, string displayName, string password, out string message);
        /// <summary>管理者新增會員：身分由管理者指定，密碼存成雜湊；帳號重複、密碼空白或太長、顯示名稱不合規定時回傳 false，message 是原因</summary>
        bool AddMember(string name, string displayName, string password, MemberRole role, out string message);
        /// <summary>
        /// 登入。密碼連續錯誤 MaxLoginFailures 次就鎖住帳號（要管理者解除），失敗時 message 會說明已錯幾次、還剩幾次機會；
        /// 不存在的帳號也用同樣的訊息與次數（記在記憶體裡），不讓人從訊息分辨帳號存不存在。clientIp 只用來寫日誌。
        /// </summary>
        bool Login(HttpResponse response, string name, string password, int cookieDays, string clientIp, out string message);
        /// <summary>管理者解除鎖定並把失敗次數歸零；找不到會員回傳 false</summary>
        bool UnlockMember(string name);
        /// <summary>管理者建立 AI 代理人帳號（沒有密碼、身分是會員、直接啟用）並產生第一組 token；token 只回傳這一次。帳號只能用英數字、底線、連字號（最多 30 字）</summary>
        bool CreateAgent(string name, string displayName, string owner, out string token, out string message);
        /// <summary>設定代理人搭配的會員；不是代理人、或搭配對象不存在／是代理人，回傳 false</summary>
        bool SetAgentOwner(string name, string owner);
        /// <summary>重新產生代理人的 token（舊的立刻失效）；token 只回傳這一次。對象不是代理人時回傳 false</summary>
        bool RegenerateAgentToken(string name, out string token, out string message);
        /// <summary>用 API token 找對應的「啟用中」代理人；token 不對、帳號停用、不是代理人都回傳 null</summary>
        Member FindAgentByToken(string token);
        /// <summary>依 Authorization: Bearer 的 token 設定身分（角色 Agent，不是管理者）；找不到有效代理人時不設定，回傳 false</summary>
        bool SetIdentityByAgentToken(HttpContext context, string token);
        /// <summary>刪除會員帳號（只刪帳號本身；他的評分、愛心、置頂等由呼叫端另外清）。找不到回傳 false。已登入的裝置因為存取權杖對不上，下次請求就失效</summary>
        bool DeleteMember(string name);
    }
}
