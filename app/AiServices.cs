using System;
using System.Linq;

namespace ClashGuard
{
    /// <summary>
    /// The AI services ClashGuard looks after: each has its own rules at the top of the profile, sent to a
    /// select group of [the exit group, REJECT] that AI 闸门 switches (see <see cref="AiGate"/>), and its
    /// own check on the overview: the address its edge saw (Cloudflare's trace) or, without one, the
    /// route the core gave a connection to it.
    /// </summary>
    sealed class AiService
    {
        public string Id = "";      // claude, chatgpt, gemini: settings and the edit summary
        public string Name = "";    // as shown, and the group's name in the templates
        public string Site = "";    // shown under the name on the overview
        public string[] Domains = new string[0]; // DOMAIN-SUFFIX values of its rules
        public string Trace, TraceFallback;      // Cloudflare traces on its own domains, or null
        public string RouteHost;                 // without a trace: the host whose route is checked

        public static readonly AiService Claude = new AiService
        {
            Id = "claude", Name = "Claude", Site = "claude.ai",
            Domains = new[] { "claude.ai", "claude.com", "anthropic.com", "claudeusercontent.com", "claudemcpclient.com" },
            Trace = "https://claude.ai/cdn-cgi/trace", TraceFallback = "https://www.anthropic.com/cdn-cgi/trace",
        };

        public static readonly AiService ChatGpt = new AiService
        {
            Id = "chatgpt", Name = "ChatGPT", Site = "chatgpt.com",
            Domains = new[] { "openai.com", "chatgpt.com", "chat.com", "oaistatic.com", "oaiusercontent.com", "sora.com" },
            Trace = "https://chatgpt.com/cdn-cgi/trace", TraceFallback = "https://openai.com/cdn-cgi/trace",
        };

        // Google serves Gemini on its own hosts under google.com and googleapis.com: only those, so the
        // rest of Google (search, the account sign-in) is not paused with it.
        public static readonly AiService Gemini = new AiService
        {
            Id = "gemini", Name = "Gemini", Site = "gemini.google.com",
            Domains = new[]
            {
                "gemini.google.com", "gemini.google", "aistudio.google.com", "generativelanguage.googleapis.com",
                "makersuite.google.com", "alkalimakersuite-pa.clients6.google.com", "proactivebackend-pa.googleapis.com", "bard.google.com",
            },
            RouteHost = "gemini.google.com",
        };

        /// <summary>In the order of their rules and groups in the templates.</summary>
        public static readonly AiService[] All = { Claude, ChatGpt, Gemini };

        /// <summary>The services on in 设置 (AI 服务): checked and shown on the overview, and paused by AI 闸门.</summary>
        public static AiService[] Watched { get { return All.Where(AiGate.ServiceOn).ToArray(); } }

        public static AiService ById(string id)
        {
            return All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The service a host belongs to (a domain of it, or under one), or null.</summary>
        public static AiService ForHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return null;
            string h = host.TrimEnd('.').ToLowerInvariant();
            return All.FirstOrDefault(s => s.Domains.Any(d => h == d || h.EndsWith("." + d, StringComparison.Ordinal)));
        }

        /// <summary>A DOMAIN or DOMAIN-SUFFIX rule ("TYPE,value,target[,opts]") for one of this service's domains.</summary>
        public bool IsRule(string rule)
        {
            string[] parts = rule.Split(',');
            if (parts.Length < 3) return false;
            string kind = parts[0].Trim().ToUpperInvariant(), val = parts[1].Trim().ToLowerInvariant();
            return (kind == "DOMAIN-SUFFIX" || kind == "DOMAIN") && Domains.Contains(val);
        }

        /// <summary>Not served where the exit is (the leak cases aside): Hong Kong and Macao, the usual cheap exits.</summary>
        public static bool UnsupportedRegion(string country)
        {
            return country == "HK" || country == "MO";
        }

        /// <summary>Claude、ChatGPT（joined for a sentence）.</summary>
        public static string Names(System.Collections.Generic.IEnumerable<AiService> list)
        {
            return string.Join(L.T("、", ", "), list.Select(s => s.Name));
        }
    }
}
