using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Infrastructure;

namespace WarehouseAssistant.Tests;

public class ConfigurationTests
{
    private static ServiceProvider Build(Dictionary<string, string?> values)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new ServiceCollection().AddWarehouseAssistantOptions(config).BuildServiceProvider();
    }

    private static Dictionary<string, string?> Valid() => new()
    {
        ["Chat:Endpoint"] = "https://api.groq.com/openai/v1",
        ["Chat:ApiKey"] = "test-key",
        ["Chat:Model"] = "openai/gpt-oss-120b",
        ["Embedding:Endpoint"] = "http://localhost:11434/v1",
        ["Embedding:ApiKey"] = "ollama",
        ["Embedding:Model"] = "nomic-embed-text",
        ["Embedding:Dimensions"] = "768",
    };

    [Fact]
    public void Valid_config_binds()
    {
        var emb = Build(Valid()).GetRequiredService<IOptions<EmbeddingOptions>>().Value;
        Assert.Equal(768, emb.Dimensions);
        Assert.Equal(400, Build(Valid()).GetRequiredService<IOptions<RagOptions>>().Value.ChunkSizeTokens);
    }

    [Fact]
    public void An_empty_environment_value_overrides_a_non_empty_default()
    {
        // How compose disables the nomic prefixes for other models: EMBEDDING_DOCUMENT_PREFIX= (empty) must win over appsettings.
        var defaults = new Dictionary<string, string?> { ["Embedding:DocumentPrefix"] = "search_document:" };
        var overrides = new Dictionary<string, string?> { ["Embedding:DocumentPrefix"] = "" };
        var config = new ConfigurationBuilder().AddInMemoryCollection(Valid()).AddInMemoryCollection(defaults).AddInMemoryCollection(overrides).Build();

        var emb = new ServiceCollection().AddWarehouseAssistantOptions(config).BuildServiceProvider()
            .GetRequiredService<IOptions<EmbeddingOptions>>().Value;

        Assert.Equal("", emb.DocumentPrefix);
    }

    [Fact]
    public void Missing_model_fails_validation()
    {
        var v = Valid(); v.Remove("Chat:Model");
        Assert.Throws<OptionsValidationException>(() => Build(v).GetRequiredService<IOptions<ChatModelOptions>>().Value);
    }

    [Fact]
    public void Out_of_range_topk_fails_validation()
    {
        var v = Valid(); v["Rag:TopK"] = "0";
        Assert.Throws<OptionsValidationException>(() => Build(v).GetRequiredService<IOptions<RagOptions>>().Value);
    }
}


/// <summary>
/// The committed defaults are the setup that was actually measured. These tests stop the three places that state them
/// (appsettings.json, .env.example, docker-compose.yml) from drifting apart or back to models nobody ran.
/// </summary>
public class CommittedDefaultsTests
{
    private const string Google = "https://generativelanguage.googleapis.com/v1beta/openai/";

    private static IConfiguration Appsettings() =>
        new ConfigurationBuilder().AddJsonFile(RepoRoot.Find("src", "WarehouseAssistant.Api", "appsettings.json")).Build();

    [Fact]
    public void The_defaults_are_the_measured_Google_setup()
    {
        var c = Appsettings();

        Assert.Equal(Google, c["Chat:Endpoint"]);
        Assert.Equal("gemini-3.5-flash-lite", c["Chat:Model"]);
        Assert.Equal(Google, c["Embedding:Endpoint"]);
        Assert.Equal("gemini-embedding-001", c["Embedding:Model"]);
        Assert.Equal("3072", c["Embedding:Dimensions"]);
        Assert.Equal("", c["Embedding:DocumentPrefix"]);   // Gemini embeddings use no task prefixes
        Assert.Equal("", c["Embedding:QueryPrefix"]);
        Assert.Equal("gemma-4-26b-a4b-it", c["Agent:Model"]);
    }

    [Fact]
    public void The_agent_default_is_not_the_phase_1_chat_model_because_that_one_cannot_call_tools()
    {
        var c = Appsettings();
        Assert.NotEqual(c["Chat:Model"], c["Agent:Model"]);
    }

    [Fact]
    public void The_defaults_become_valid_options_once_only_the_keys_are_supplied()
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile(RepoRoot.Find("src", "WarehouseAssistant.Api", "appsettings.json"))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Chat:ApiKey"] = "k", ["Embedding:ApiKey"] = "k" })
            .Build();
        using var sp = new ServiceCollection().AddWarehouseAssistantOptions(config).AddWarehouseAgent(config).BuildServiceProvider();

        Assert.Equal(3072, sp.GetRequiredService<IOptions<EmbeddingOptions>>().Value.Dimensions);
        Assert.Equal("gemini-3.5-flash-lite", sp.GetRequiredService<IOptions<ChatModelOptions>>().Value.Model);
        Assert.Equal("gemma-4-26b-a4b-it", sp.GetRequiredService<IOptions<AgentOptions>>().Value.Model);
    }

    [Fact]
    public void Without_a_key_the_defaults_fail_at_startup_instead_of_on_the_first_request()
    {
        using var sp = new ServiceCollection().AddWarehouseAssistantOptions(Appsettings()).BuildServiceProvider();
        Assert.ThrowsAny<Exception>(() => sp.GetRequiredService<IOptions<ChatModelOptions>>().Value);
    }

    [Fact]
    public void Env_example_and_compose_agree_with_appsettings_on_every_default_model()
    {
        var c = Appsettings();
        var env = File.ReadAllLines(RepoRoot.Find(".env.example")).Where(l => !l.TrimStart().StartsWith('#')).ToList();
        var compose = File.ReadAllText(RepoRoot.Find("docker-compose.yml"));

        foreach (var expected in new[]
        {
            $"CHAT_MODEL={c["Chat:Model"]}", $"AGENT_MODEL={c["Agent:Model"]}", $"EMBEDDING_MODEL={c["Embedding:Model"]}",
            $"EMBEDDING_DIMENSIONS={c["Embedding:Dimensions"]}", $"CHAT_ENDPOINT={c["Chat:Endpoint"]}", $"EMBEDDING_ENDPOINT={c["Embedding:Endpoint"]}",
        })
            Assert.Contains(expected, env);

        Assert.Contains($"${{CHAT_MODEL:-{c["Chat:Model"]}}}", compose);
        Assert.Contains($"${{AGENT_MODEL:-{c["Agent:Model"]}}}", compose);
        Assert.Contains($"${{EMBEDDING_MODEL:-{c["Embedding:Model"]}}}", compose);
        Assert.Contains($"${{EMBEDDING_DIMENSIONS:-{c["Embedding:Dimensions"]}}}", compose);
        Assert.Contains($"${{CHAT_ENDPOINT:-{c["Chat:Endpoint"]}}}", compose);
        Assert.Contains($"${{EMBEDDING_ENDPOINT:-{c["Embedding:Endpoint"]}}}", compose);
    }

    [Fact]
    public void No_local_model_server_is_part_of_the_compose_setup()
    {
        // Ollama was removed (never run, and its image needs several GB). Only the Google setup is shipped and documented.
        foreach (var file in new[] { "docker-compose.yml", "docker-compose.sql.yml", ".env.example", ".env.eval.example" })
            Assert.DoesNotContain("ollama", File.ReadAllText(RepoRoot.Find(file)).Replace("Ollama and Groq options that used to be listed here were removed untested", ""), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("groq", File.ReadAllText(RepoRoot.Find(".env.eval.example")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void No_committed_file_holds_a_real_looking_key()
    {
        foreach (var path in new[] { RepoRoot.Find(".env.example"), RepoRoot.Find(".env.eval.example"), RepoRoot.Find("docker-compose.yml"),
                                     RepoRoot.Find("src", "WarehouseAssistant.Api", "appsettings.json") })
            Assert.DoesNotMatch(@"AQ\.[A-Za-z0-9_-]{20,}|AIza[A-Za-z0-9_-]{30,}|gsk_[A-Za-z0-9]{20,}|sk-[A-Za-z0-9]{20,}", File.ReadAllText(path));
    }
}

public class DockerBuildContextTests
{
    [Fact]
    public void The_docker_build_context_excludes_host_build_output_and_secret_files()
    {
        var lines = File.ReadAllLines(RepoRoot.Find(".dockerignore")).Select(l => l.Trim()).ToList();

        // bin/obj hold Windows paths and stale restore data; .env.* files hold keys; logs and eval-results are local output.
        foreach (var required in new[] { "**/bin/", "**/obj/", ".env", ".env.*", "eval-results/", "logs/", ".git/" })
            Assert.Contains(required, lines);
        // the two example files are safe and meant to be committed
        Assert.Contains("!.env.example", lines);
        Assert.Contains("!.env.eval.example", lines);
    }
}

public class SqlComposeTests
{
    private static string Sql() => File.ReadAllText(RepoRoot.Find("docker-compose.sql.yml"));

    [Fact]
    public void Both_passwords_are_required_from_the_environment_and_never_written_in_the_file()
    {
        var text = Sql();

        Assert.Contains("MSSQL_SA_PASSWORD: ${MSSQL_SA_PASSWORD:?", text);
        Assert.Contains("WMS_AGENT_PASSWORD: ${WMS_AGENT_PASSWORD:?", text);
        // every Password= in a connection string must be an interpolation, never a literal
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"Password=([^;\s]+)"))
            Assert.StartsWith("${", m.Groups[1].Value);
    }

    [Fact]
    public void The_api_connects_as_the_least_privilege_login_and_only_the_seed_job_uses_sa()
    {
        var lines = Sql().Split('\n');
        var apiLine = lines.Single(l => l.Contains("User Id=wms_agent"));
        var saLine = lines.Single(l => l.Contains("User Id=sa"));

        Assert.True(Array.IndexOf(lines, apiLine) > Array.IndexOf(lines, lines.Single(l => l.TrimStart().StartsWith("api:"))), "wms_agent belongs to the api service");
        Assert.True(Array.IndexOf(lines, saLine) < Array.IndexOf(lines, lines.Single(l => l.TrimStart().StartsWith("api:"))), "sa belongs to the seed job, before the api service");
        Assert.Contains("--agent-login", Sql());
    }

    [Fact]
    public void The_database_port_is_published_to_this_computer_only()
    {
        var port = Sql().Split('\n').Single(l => l.Contains("1433"));
        Assert.Contains("127.0.0.1:", port);
    }

    [Fact]
    public void The_api_waits_for_the_seed_job_and_the_default_compose_file_is_unchanged_by_it()
    {
        Assert.Contains("wms-init: { condition: service_completed_successfully }", Sql());
        var main = File.ReadAllText(RepoRoot.Find("docker-compose.yml"));
        Assert.DoesNotContain("sqlserver", main);   // SQL Server stays opt-in
    }

    [Fact]
    public void The_dockerfile_keeps_the_api_as_the_last_stage_so_a_plain_build_still_makes_the_api()
    {
        var stages = File.ReadAllLines(RepoRoot.Find("docker", "Dockerfile")).Where(l => l.StartsWith("FROM ")).ToList();
        Assert.EndsWith(" AS api", stages[^1]);
        Assert.Contains(stages, s => s.EndsWith(" AS dbsetup"));
    }

    [Fact]
    public void The_example_env_file_names_both_passwords_but_gives_no_value()
    {
        var lines = File.ReadAllLines(RepoRoot.Find(".env.example")).Where(l => !l.TrimStart().StartsWith('#')).ToList();
        Assert.Contains("MSSQL_SA_PASSWORD=", lines);
        Assert.Contains("WMS_AGENT_PASSWORD=", lines);
    }
}

public class DirectEndpointDefaultsTests
{
    [Fact]
    public void The_api_keeps_the_direct_endpoints_on_by_default_and_docker_turns_them_off()
    {
        var settings = new ConfigurationBuilder().AddJsonFile(RepoRoot.Find("src", "WarehouseAssistant.Api", "appsettings.json")).Build();
        Assert.Equal("True", settings["Api:ExposeDirectEndpoints"], ignoreCase: true);   // outside Docker nothing changes

        var compose = File.ReadAllText(RepoRoot.Find("docker-compose.yml"));
        Assert.Contains("Api__ExposeDirectEndpoints: ${API_EXPOSE_DIRECT_ENDPOINTS:-false}", compose);   // the container exposes /query only
        Assert.Contains("API_EXPOSE_DIRECT_ENDPOINTS=", File.ReadAllText(RepoRoot.Find(".env.example")));
    }
}
