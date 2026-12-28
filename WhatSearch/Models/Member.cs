using System;
using System.Security.Principal;
using System.Text.Json.Serialization;
using WhatSearch.Models.JsonConverters;

namespace WhatSearch.Models
{
    public class UserIdentity : IIdentity
    {
        public UserIdentity(string name)
        {
            this.Name = name;
        }

        public string AuthenticationType
        {
            get
            {
                return "Token";
            }
        }

        public bool IsAuthenticated
        {
            get
            {
                return string.IsNullOrEmpty(Name) == false;
            }
        }

        public string Name { get; set; }
    }

    public class Member
    {
        [JsonPropertyName("name")]
        public string Name { get; set; }
        [JsonPropertyName("display")]
        public string DisplayName { get; set; }
        [JsonPropertyName("pic")]
        public string Picture { get; set; }
        [JsonPropertyName("token")]
        public string AccessToken { get; set; }
        [JsonPropertyName("pwd")]
        public string PasswordHash { get; set; }
        [JsonPropertyName("pwdFmt")]
        public PasswordFormat PasswordFormat { get; set; }
        [JsonPropertyName("status")]
        public MemberStatus Status { get; set; }
        [JsonConverter(typeof(BoolConverter))]
        [JsonPropertyName("admin")]
        public bool IsAdmin { get; set; }
        [JsonPropertyName("create")]
        public DateTime CreateTime { get; set; }
        [JsonPropertyName("access")]
        public DateTime LastAccessTime { get; set; }
        /// <summary>連續輸入錯誤密碼的次數；密碼正確、管理者解除鎖定或重設密碼後歸零</summary>
        [JsonPropertyName("fails")]
        public int FailedLoginCount { get; set; }
        /// <summary>密碼連續錯誤太多次而被鎖住：鎖住期間連正確的密碼都不能登入，要由管理者解除（已經登入的裝置不受影響）</summary>
        [JsonPropertyName("locked")]
        public bool Locked { get; set; }
        /// <summary>AI 代理人帳號：沒有密碼、不能登入，只能用 Authorization: Bearer 的 API token 連線；權限等同會員，但不能用後台、帳號與上傳</summary>
        [JsonPropertyName("agent")]
        public bool IsAgent { get; set; }
        /// <summary>代理人 token 的 SHA-256（小寫 16 進位）；token 本身只在建立或重新產生時顯示一次，不留存</summary>
        [JsonPropertyName("tokenHash")]
        public string AgentTokenHash { get; set; }
        /// <summary>代理人 token 最近一次產生的時間</summary>
        [JsonPropertyName("tokenAt")]
        public DateTime? AgentTokenTime { get; set; }
        /// <summary>代理人搭配的會員帳號：代理人看到的評分星等就是這位會員的（唯讀）。沒搭配是 null</summary>
        [JsonPropertyName("owner")]
        public string OwnerName { get; set; }
    }

    /// <summary>管理頁可以設定的身分：管理者（已啟用）、會員（已啟用）、待啟用（不能登入）</summary>
    public enum MemberRole
    {
        Admin = 0,
        Member = 1,
        Pending = 2
    }

    public enum MemberStatus
    {
        Invalice = 0,
        Active = 1,
        TryPasswrodTooMany = 2
    }

    public enum PasswordFormat
    {
        PlainText = 0,
        Hashed = 1
    }
}
