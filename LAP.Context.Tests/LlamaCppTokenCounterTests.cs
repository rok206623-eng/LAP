
using LAP.Core.Chat;
using LAP.Models.Engines.Api;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace LAP.Context.Tests;

[TestClass]
public class LlamaCppTokenCounterTests
{
    [TestMethod]
    public async Task CountTokensAsync_MatchesLlamaCppPromptUsage()
    {
        using var httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60)
        };

        var serverAddress = new Uri("http://127.0.0.1:8080"); 

        var messages = new[]
        {
            new ChatMessage(
                ChatRole.System,
                "Ты — помощник LAP. Отвечай кратко."),

            new ChatMessage(
                ChatRole.User,
                "Привет! Проверка подсчёта токенов.")
        };

        var tokenCounter = new LlamaCppTokenCounter(
            httpClient,
            serverAddress);

        int countedTokens = await tokenCounter.CountTokensAsync(
            messages);

        using HttpResponseMessage response =
            await httpClient.PostAsJsonAsync(
                new Uri(serverAddress, "/v1/chat/completions"),
                new
                {
                    messages = new[]
                    {
                        new
                        {
                            role = "system",
                            content = "Ты — помощник LAP. Отвечай кратко."
                        },
                        new
                        {
                            role = "user",
                            content = "Привет! Проверка подсчёта токенов."
                        }
                    },
                    max_tokens = 1,
                    stream = false
                });

        response.EnsureSuccessStatusCode();

        using JsonDocument document =
            await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync());

        int actualPromptTokens = document.RootElement
            .GetProperty("usage")
            .GetProperty("prompt_tokens")
            .GetInt32();

        Assert.AreEqual(actualPromptTokens, countedTokens);
    }
}
