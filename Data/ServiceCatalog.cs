using System.Collections.Generic;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Data
{
    public static class ServiceCatalog
    {
        public static List<ServiceGroup> GetDefaultServices()
        {
            return new List<ServiceGroup>
            {
                new ServiceGroup
                {
                    Id = "chatgpt",
                    Name = "ChatGPT / OpenAI",
                    Description = "Веб-версия, авторизация, API и голос LiveKit",
                    ProbeDomain = "chatgpt.com",
                    Domains = new List<string>
                    {
                        "chatgpt.com",
                        ".chatgpt.com",
                        "openai.com",
                        ".openai.com",
                        "oaistatic.com",
                        ".oaistatic.com",
                        "oaiusercontent.com",
                        ".oaiusercontent.com",
                        "chatgpt.livekit.cloud",
                        ".chatgpt.livekit.cloud"
                    }
                },
                new ServiceGroup
                {
                    Id = "claude",
                    Name = "Claude (Anthropic)",
                    Description = "claude.ai, консоль и API Anthropic",
                    ProbeDomain = "claude.ai",
                    Domains = new List<string>
                    {
                        "claude.ai",
                        ".claude.ai",
                        "anthropic.com",
                        ".anthropic.com",
                        "claude.com",
                        ".claude.com",
                        "claudeusercontent.com",
                        ".claudeusercontent.com"
                    }
                },
                new ServiceGroup
                {
                    Id = "gemini",
                    Name = "Gemini / AI Studio (веб)",
                    Description = "Веб-версии Gemini, AI Studio, NotebookLM, Jules, Labs, Opal (совместимо с Antigravity Bypass)",
                    ProbeDomain = "gemini.google.com",
                    Domains = new List<string>
                    {
                        "gemini.google.com",
                        ".gemini.google.com",
                        "gemini.google",
                        ".gemini.google",
                        ".gemini.gstatic.com",
                        ".bard.google.com",
                        ".generativeai.google",
                        "aistudio.google.com",
                        ".aistudio.google.com",
                        "ai.studio",
                        ".ai.studio",
                        "ai.google.dev",
                        ".ai.google.dev",
                        "makersuite.google.com",
                        ".makersuite.google.com",
                        ".alkalicore-pa.clients6.google.com",
                        ".alkalimakersuite-pa.clients6.google.com",
                        ".webchannel-alkalimakersuite-pa.clients6.google.com",
                        ".alkalimakersuite-pa.googleapis.com",
                        ".alkalimakersuiteapplets.pa.googleapis.com",
                        "aisandbox-pa.googleapis.com",
                        ".aisandbox-pa.googleapis.com",
                        "aiplatform.googleapis.com",
                        ".aiplatform.googleapis.com",
                        "s-aiplatform.googleapis.com",
                        ".s-aiplatform.googleapis.com",
                        "notebooklm.google.com",
                        ".notebooklm.google.com",
                        ".notebooklm.google",
                        ".notebooklm.googleapis.com",
                        ".notebooklm-pa.googleapis.com",
                        "deepmind.google",
                        ".deepmind.google",
                        ".deepmind.com",
                        "geminiweb-pa.clients6.google.com",
                        ".geminiweb-pa.clients6.google.com",
                        "waa-pa.clients6.google.com",
                        "push.clients6.google.com",
                        "proactivebackend-pa.googleapis.com",
                        "robinfrontend-pa.googleapis.com",
                        "content-push.googleapis.com",
                        "content.googleapis.com",
                        "gemini.app.google",
                        ".gemini.app.google",
                        "jules.google.com",
                        ".jules.google.com",
                        "jules.google",
                        ".jules.google",
                        "labs.google",
                        ".labs.google",
                        "opal.google",
                        ".opal.google"
                    }
                },
                new ServiceGroup
                {
                    Id = "antigravity-api",
                    Name = "Gemini API / Cloud Code",
                    Description = "generativelanguage, cloudcode-pa, aicode (не включать вместе с Antigravity Bypass)",
                    ProbeDomain = "generativelanguage.googleapis.com",
                    Domains = new List<string>
                    {
                        "generativelanguage.googleapis.com",
                        ".generativelanguage.googleapis.com",
                        "cloudcode-pa.googleapis.com",
                        "daily-cloudcode-pa.googleapis.com",
                        "aicode.googleapis.com"
                    }
                },
                new ServiceGroup
                {
                    Id = "google-antigravity",
                    Name = "Google Antigravity",
                    Description = "IDE, CLI, App и Cloud Code (daily-cloudcode-pa, aicode, antigravity-pa). При активном Antigravity Bypass его правила сохраняются.",
                    ProbeDomain = "daily-cloudcode-pa.googleapis.com",
                    Domains = new List<string>
                    {
                        "antigravity.google",
                        ".antigravity.google",
                        "antigravity.google.com",
                        "antigravity-pa.googleapis.com",
                        "antigravity.googleapis.com",
                        "antigravity-unleash.goog",
                        "daily-cloudcode-pa.googleapis.com",
                        "daily-cloudcode-pa.sandbox.googleapis.com",
                        "cloudcode-pa.googleapis.com",
                        "cloudaicompanion.googleapis.com",
                        "cloudaicompanion.sandbox.googleapis.com",
                        "optimizationguide-pa.googleapis.com",
                        "developerprofiles-pa.googleapis.com",
                        "aicode.googleapis.com",
                        "aida.googleapis.com",
                        "aisandbox-pa.googleapis.com",
                        "geller-pa.googleapis.com",
                        "aiplatform.googleapis.com",
                        "s-aiplatform.googleapis.com"
                    }
                },
                new ServiceGroup
                {
                    Id = "github-copilot",
                    Name = "GitHub Copilot",
                    Description = "Ассистент и прокси Copilot в IDE",
                    ProbeDomain = "api.githubcopilot.com",
                    Domains = new List<string>
                    {
                        "githubcopilot.com",
                        ".githubcopilot.com",
                        "copilot.github.com",
                        "copilot-proxy.githubusercontent.com",
                        "copilot-telemetry.githubusercontent.com"
                    }
                },
                new ServiceGroup
                {
                    Id = "ms-copilot",
                    Name = "Microsoft Copilot",
                    Description = "Веб-чат Microsoft Copilot",
                    ProbeDomain = "copilot.microsoft.com",
                    Domains = new List<string>
                    {
                        "copilot.microsoft.com",
                        ".copilot.microsoft.com",
                        "sydney.bing.com",
                        "edgeservices.bing.com"
                    }
                },
                new ServiceGroup
                {
                    Id = "grok",
                    Name = "Grok (xAI)",
                    Description = "Веб-интерфейс и API xAI Grok",
                    ProbeDomain = "grok.com",
                    Domains = new List<string>
                    {
                        "grok.com",
                        ".grok.com",
                        "x.ai",
                        ".x.ai"
                    }
                },
                new ServiceGroup
                {
                    Id = "perplexity",
                    Name = "Perplexity AI",
                    Description = "Поиск и ассистент Perplexity",
                    ProbeDomain = "perplexity.ai",
                    Domains = new List<string>
                    {
                        "perplexity.ai",
                        ".perplexity.ai"
                    }
                },
                new ServiceGroup
                {
                    Id = "cursor-windsurf",
                    Name = "Cursor / Windsurf",
                    Description = "ИИ-редакторы Cursor и Windsurf / Codeium",
                    ProbeDomain = "api2.cursor.sh",
                    Domains = new List<string>
                    {
                        "cursor.sh",
                        ".cursor.sh",
                        "cursor.com",
                        ".cursor.com",
                        "codeium.com",
                        ".codeium.com",
                        "windsurf.com",
                        ".windsurf.com"
                    }
                },
                new ServiceGroup
                {
                    Id = "notion",
                    Name = "Notion",
                    Description = "Рабочее пространство Notion и Notion AI",
                    ProbeDomain = "notion.so",
                    Domains = new List<string>
                    {
                        "notion.so",
                        ".notion.so",
                        "notion.site",
                        ".notion.site"
                    }
                },
                new ServiceGroup
                {
                    Id = "jetbrains",
                    Name = "JetBrains / AI",
                    Description = "Аккаунт, загрузка IDE и JetBrains AI",
                    ProbeDomain = "account.jetbrains.com",
                    Domains = new List<string>
                    {
                        "jetbrains.com",
                        ".jetbrains.com",
                        "jetbrains.ai",
                        ".jetbrains.ai"
                    }
                },
                new ServiceGroup
                {
                    Id = "spotify",
                    Name = "Spotify",
                    Description = "Веб-плеер, авторизация и медиа Spotify",
                    ProbeDomain = "open.spotify.com",
                    Domains = new List<string>
                    {
                        "spotify.com",
                        ".spotify.com",
                        ".scdn.co",
                        ".spotifycdn.com"
                    }
                },
                new ServiceGroup
                {
                    Id = "discord",
                    Name = "Discord (DoH + DPI)",
                    Description = "Маршрутизация DNS Discord через DoH без утечек IPv6/HTTPS (работает вместе с Zapret)",
                    ProbeDomain = "discord.com",
                    IsDpiBypassService = true,
                    Domains = new List<string>
                    {
                        "discord.com",
                        ".discord.com",
                        "discord.gg",
                        ".discord.gg",
                        "discordapp.com",
                        ".discordapp.com",
                        "discordapp.net",
                        ".discordapp.net",
                        "discord.media",
                        ".discord.media",
                        "discordcdn.com",
                        ".discordcdn.com",
                        "discordstatus.com",
                        ".discordstatus.com",
                        "discord.gift",
                        ".discord.gift",
                        "discord.co",
                        ".discord.co",
                        "discord.app",
                        ".discord.app"
                    }
                },
                new ServiceGroup
                {
                    Id = "telegram-web",
                    Name = "Telegram (веб и t.me)",
                    Description = "Ссылки t.me, web.telegram.org, telegram.org, telesco.pe (авто-резерв Telegram Edge) и tdesktop.com",
                    ProbeDomain = "telegram.org",
                    Domains = new List<string>
                    {
                        "telegram.org",
                        ".telegram.org",
                        "t.me",
                        ".t.me",
                        "telegram.me",
                        ".telegram.me",
                        "telegra.ph",
                        ".telegra.ph",
                        "telesco.pe",
                        ".telesco.pe",
                        "tdesktop.com",
                        ".tdesktop.com"
                    }
                },
                new ServiceGroup
                {
                    Id = "youtube",
                    Name = "YouTube (DoH + DPI)",
                    Description = "Маршрутизация DNS YouTube, googlevideo и ytimg через DoH без утечек IPv6/HTTPS (для работы нужен Zapret)",
                    ProbeDomain = "www.youtube.com",
                    IsDpiBypassService = true,
                    Domains = new List<string>
                    {
                        "youtube.com",
                        ".youtube.com",
                        "youtu.be",
                        ".youtu.be",
                        "googlevideo.com",
                        ".googlevideo.com",
                        "ytimg.com",
                        ".ytimg.com",
                        "ggpht.com",
                        ".ggpht.com",
                        "youtube-nocookie.com",
                        ".youtube-nocookie.com",
                        "yt.be",
                        ".yt.be",
                        "youtubei.googleapis.com",
                        "jnn-pa.googleapis.com"
                    }
                }
            };
        }
    }
}
