using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace TDM.Services
{
    public sealed record TranslationResult(string Text, string Provider);

    public static class TranslationService
    {
        private static readonly HttpClient Http = BuildHttpClient();

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
        };

        private static readonly string[] LibreEndpoints =
        {
            "https://translate.argosopentech.com/translate",
            "https://libretranslate.de/translate",
        };

        public static async Task<TranslationResult> TranslateAsync(
            string inputText,
            string sourceLanguage,
            string targetLanguage,
            CancellationToken cancellationToken = default
        )
        {
            if (string.IsNullOrWhiteSpace(inputText))
                throw new ArgumentException("Input text cannot be empty.", nameof(inputText));

            if (string.IsNullOrWhiteSpace(targetLanguage))
                throw new ArgumentException(
                    "Target language cannot be empty.",
                    nameof(targetLanguage)
                );

            sourceLanguage = string.IsNullOrWhiteSpace(sourceLanguage) ? "auto" : sourceLanguage;

            Exception? lastError = null;

            foreach (var endpoint in LibreEndpoints)
            {
                try
                {
                    var translated = await TranslateViaLibreAsync(
                        endpoint,
                        inputText,
                        sourceLanguage,
                        targetLanguage,
                        cancellationToken
                    );

                    if (!string.IsNullOrWhiteSpace(translated))
                        return new TranslationResult(translated, "LibreTranslate");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }

            try
            {
                var translated = await TranslateViaMyMemoryAsync(
                    inputText,
                    sourceLanguage,
                    targetLanguage,
                    cancellationToken
                );

                if (!string.IsNullOrWhiteSpace(translated))
                    return new TranslationResult(translated, "MyMemory");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }

            throw new InvalidOperationException(
                "No translation endpoint is currently available. Try again in a moment.",
                lastError
            );
        }

        private static HttpClient BuildHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TDM", "1.0"));
            return client;
        }

        private static async Task<string?> TranslateViaLibreAsync(
            string endpoint,
            string inputText,
            string sourceLanguage,
            string targetLanguage,
            CancellationToken cancellationToken
        )
        {
            var request = new LibreTranslateRequest
            {
                Q = inputText,
                Source = sourceLanguage,
                Target = targetLanguage,
                Format = "text",
            };

            var requestJson = JsonSerializer.Serialize(request);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(requestJson, Encoding.UTF8, "application/json"),
            };

            using var response = await Http.SendAsync(httpRequest, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"LibreTranslate failed ({(int)response.StatusCode}): {body}"
                );
            }

            var parsed = JsonSerializer.Deserialize<LibreTranslateResponse>(body, JsonOptions);
            return parsed?.TranslatedText;
        }

        private static async Task<string?> TranslateViaMyMemoryAsync(
            string inputText,
            string sourceLanguage,
            string targetLanguage,
            CancellationToken cancellationToken
        )
        {
            var query = Uri.EscapeDataString(inputText);
            var languagePair = Uri.EscapeDataString($"{sourceLanguage}|{targetLanguage}");
            var endpoint =
                $"https://api.mymemory.translated.net/get?q={query}&langpair={languagePair}";

            using var response = await Http.GetAsync(endpoint, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"MyMemory failed ({(int)response.StatusCode}): {body}"
                );
            }

            var parsed = JsonSerializer.Deserialize<MyMemoryResponse>(body, JsonOptions);
            var translated = parsed?.ResponseData?.TranslatedText;
            return string.IsNullOrWhiteSpace(translated) ? null : WebUtility.HtmlDecode(translated);
        }

        private sealed class LibreTranslateRequest
        {
            [JsonPropertyName("q")]
            public string Q { get; init; } = "";

            [JsonPropertyName("source")]
            public string Source { get; init; } = "auto";

            [JsonPropertyName("target")]
            public string Target { get; init; } = "en";

            [JsonPropertyName("format")]
            public string Format { get; init; } = "text";
        }

        private sealed class LibreTranslateResponse
        {
            [JsonPropertyName("translatedText")]
            public string? TranslatedText { get; init; }
        }

        private sealed class MyMemoryResponse
        {
            [JsonPropertyName("responseData")]
            public MyMemoryResponseData? ResponseData { get; init; }
        }

        private sealed class MyMemoryResponseData
        {
            [JsonPropertyName("translatedText")]
            public string? TranslatedText { get; init; }
        }
    }
}
