using System;
using System.Collections.Generic;

namespace OpenPixel.Services
{
    /// <summary>
    /// Lightweight, local-first ad & tracker blocker for the NovaDock In-Island Web Drawer.
    /// Blocks known ad networks, analytics/tracking beacons, and YouTube ad endpoints at the
    /// WebResourceRequested layer, and injects cosmetic CSS + video-ad skip helpers.
    /// </summary>
    public static class WebAdBlocker
    {
        private static readonly string[] BlockedDomains =
        {
            "doubleclick.net",
            "googlesyndication.com",
            "googleadservices.com",
            "googletagmanager.com",
            "google-analytics.com",
            "adservice.google.com",
            "pagead2.googlesyndication.com",
            "tpc.googlesyndication.com",
            "amazon-adsystem.com",
            "taboola.com",
            "outbrain.com",
            "criteo.com",
            "criteo.net",
            "adroll.com",
            "pubmatic.com",
            "rubiconproject.com",
            "openx.net",
            "adnxs.com",
            "casalemedia.com",
            "scorecardresearch.com",
            "quantserve.com",
            "moatads.com",
            "adsafeprotected.com",
            "doubleverify.com",
            "media.net",
            "sharethrough.com",
            "33across.com",
            "bidswitch.net",
            "demdex.net",
            "krxd.net",
            "bluekai.com",
            "hotjar.com",
            "mixpanel.com",
            "segment.io",
            "segment.com",
            "clarity.ms",
            "analytics.tiktok.com",
            "ads-twitter.com",
            "ads.linkedin.com",
            "snap.licdn.com",
            "ad.doubleclick.net",
            "static.ads-twitter.com",
            "bat.bing.com",
            "zedo.com",
            "popads.net",
            "propellerads.com",
            "adsterra.com",
            "mgid.com",
            "revcontent.com",
            "smartadserver.com",
            "yieldmo.com",
            "teads.tv",
            "spotxchange.com",
            "innovid.com",
            "serving-sys.com"
        };

        private static readonly string[] BlockedPathFragments =
        {
            "/pagead/",
            "/api/stats/ads",
            "/ptracking",
            "/get_midroll_info",
            "/pcs/activeview",
            "/generate_204?ad",
            "connect.facebook.net/en_US/fbevents.js",
            "connect.facebook.net/signals/",
            "/pixel/track",
            "/ads/ga-audiences",
            "/adsid/",
            "/adserver/",
            "/adsystem/"
        };

        public static bool IsBlocked(string rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return false;
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri uri)) return false;
            if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string host = uri.Host;
            if (!string.IsNullOrEmpty(host))
            {
                for (int i = 0; i < BlockedDomains.Length; i++)
                {
                    string domain = BlockedDomains[i];
                    if (host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
                        host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            string pathAndQuery = uri.PathAndQuery;
            for (int i = 0; i < BlockedPathFragments.Length; i++)
            {
                if (pathAndQuery.Contains(BlockedPathFragments[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public const string CosmeticScript = @"
(() => {
  if (window.__novaAdBlockInstalled) return;
  window.__novaAdBlockInstalled = true;

  const style = document.createElement('style');
  style.id = 'novadock-adblock-css';
  style.textContent = `
    ins.adsbygoogle,
    .adsbygoogle,
    [id^='div-gpt-ad'],
    [id^='google_ads_iframe'],
    [class*='ad-slot'],
    [class*='ad-banner'],
    [data-ad-slot],
    ytd-ad-slot-renderer,
    ytd-banner-promo-renderer,
    ytd-promoted-sparkles-web-renderer,
    ytd-display-ad-renderer,
    #masthead-ad,
    #player-ads,
    .ytp-ad-overlay-container,
    .ytp-ad-text-overlay {
      display: none !important;
      visibility: hidden !important;
      height: 0 !important;
      min-height: 0 !important;
      pointer-events: none !important;
    }
  `;
  (document.head || document.documentElement).appendChild(style);

  const skipYtAd = () => {
    try {
      const player = document.querySelector('#movie_player');
      if (player && player.classList.contains('ad-showing')) {
        const video = player.querySelector('video');
        if (video && isFinite(video.duration) && video.duration > 0) {
          video.muted = true;
          video.currentTime = video.duration;
        }
        const skipBtn = document.querySelector('.ytp-skip-ad-button, .ytp-ad-skip-button, .ytp-ad-skip-button-modern');
        if (skipBtn) skipBtn.click();
      }
    } catch {}
  };

  setInterval(skipYtAd, 450);
})();
";
    }
}
