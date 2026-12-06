using System.Globalization;

namespace WarehouseAssistant.Eval;

/// <summary>Per-run overrides of the RAG settings. Anything left null comes from configuration.</summary>
public sealed record Overrides(int? ChunkSize = null, int? Overlap = null, bool? Merge = null, int? TopK = null, double? MinScore = null, bool NoCache = false);

public sealed class RunOptions
{
    public string? QuestionsPath { get; private set; }
    public string? Label { get; private set; }
    public Overrides Overrides { get; private set; } = new();
    public bool Answers { get; private set; }
    public int DelayMs { get; private set; }
    public bool NoIngest { get; private set; }
    /// <summary>"qdrant" (default) or "memory": exact in-process search, no Qdrant needed.</summary>
    public string Store { get; private set; } = "qdrant";
    /// <summary>Make one real call to each configured provider and report, then exit.</summary>
    public bool Check { get; private set; }
    public string? OutDir { get; private set; }
    public bool ValidateOnly { get; private set; }
    /// <summary>Evaluate the Phase 2 agent (tool choice, arguments, facts) instead of document retrieval.</summary>
    public bool Agent { get; private set; }
    public int Repeats { get; private set; } = 1;
    /// <summary>With --agent: only these question ids (a quick screening run).</summary>
    public IReadOnlyList<string>? Only { get; private set; }
    /// <summary>Saved agent reports to compare side by side.</summary>
    public IReadOnlyList<string>? CompareAgent { get; private set; }
    public bool Help { get; private set; }
    public (string Before, string After)? Compare { get; private set; }
    /// <summary>Swept settings, e.g. chunk -> [200,400,800]. Keys: chunk, overlap, merge, k.</summary>
    public IReadOnlyDictionary<string, string[]>? Sweep { get; private set; }

    public static readonly string Usage = """
        Warehouse Assistant retrieval evaluation

        Usage: dotnet run --project src/WarehouseAssistant.Eval -- [options]

          --label NAME            name for this run (default: derived from settings)
          --chunk-size N          chunk size in tokens          (default: from configuration)
          --overlap N             overlap percent               (default: from configuration)
          --merge true|false      merge small sections          (default: from configuration)
          --top-k N               k used for the headline metric
          --min-score X           similarity cut-off for declining
          --answers               also run the full answer pipeline (calls the chat model)
          --delay-ms N            pause between model/embedding calls (free-tier rate limits)
          --no-ingest             skip ingestion; evaluate the collection as it is (qdrant only)
          --store qdrant|memory   vector store; memory = exact in-process search, no Qdrant needed
          --check                 make one real call to each configured provider, then exit
          --no-cache              do not use the on-disk embedding cache (eval-results/embedding-cache)
          --questions PATH        question set (default: data/eval/questions.json)
          --out DIR               where JSON reports go (default: eval-results)
          --sweep k=v1,v2 ...     run every combination, e.g. --sweep chunk=200,400,800 merge=false,true
          --compare A.json B.json show what moved between two saved reports
          --validate              check the question set against the documents and exit
          --agent                 evaluate the Phase 2 agent (needs ConnectionStrings__Warehouse; default set data/eval/agent-questions.json)
          --repeats N             with --agent: ask every question N times (1 to 10) to see how stable the choices are
          --only D01,S05,...      with --agent: ask only these question ids (a quick screening of a candidate model)
          --compare-agent A.json B.json ...   compare saved agent reports side by side (on the questions they share)
        """;

    public static RunOptions Parse(string[] args)
    {
        var o = new RunOptions();
        int? chunk = null, overlap = null, topK = null;
        bool? merge = null;
        var noCache = false;
        double? minScore = null;

        string Next(ref int i, string flag) =>
            i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{flag} needs a value");

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h": o.Help = true; break;
                case "--label": o.Label = Next(ref i, "--label"); break;
                case "--chunk-size": chunk = int.Parse(Next(ref i, "--chunk-size"), CultureInfo.InvariantCulture); break;
                case "--overlap": overlap = int.Parse(Next(ref i, "--overlap"), CultureInfo.InvariantCulture); break;
                case "--merge": merge = bool.Parse(Next(ref i, "--merge")); break;
                case "--top-k": topK = int.Parse(Next(ref i, "--top-k"), CultureInfo.InvariantCulture); break;
                case "--min-score": minScore = double.Parse(Next(ref i, "--min-score"), CultureInfo.InvariantCulture); break;
                case "--answers": o.Answers = true; break;
                case "--delay-ms": o.DelayMs = int.Parse(Next(ref i, "--delay-ms"), CultureInfo.InvariantCulture); break;
                case "--no-ingest": o.NoIngest = true; break;
                case "--check": o.Check = true; break;
                case "--no-cache": noCache = true; break;
                case "--store":
                    o.Store = Next(ref i, "--store").ToLowerInvariant();
                    if (o.Store is not ("qdrant" or "memory")) throw new ArgumentException("--store must be qdrant or memory");
                    break;
                case "--questions": o.QuestionsPath = Next(ref i, "--questions"); break;
                case "--out": o.OutDir = Next(ref i, "--out"); break;
                case "--validate": o.ValidateOnly = true; break;
                case "--agent": o.Agent = true; break;
                case "--only": o.Only = Next(ref i, "--only").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries); break;
                case "--compare-agent":
                    var files = new List<string>();
                    while (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) files.Add(args[++i]);
                    if (files.Count < 2) throw new ArgumentException("--compare-agent needs at least two report files");
                    o.CompareAgent = files;
                    break;
                case "--repeats": o.Repeats = int.Parse(Next(ref i, "--repeats"), CultureInfo.InvariantCulture); if (o.Repeats is < 1 or > 10) throw new ArgumentException("--repeats must be 1 to 10"); break;
                case "--compare":
                    o.Compare = (Next(ref i, "--compare"), Next(ref i, "--compare"));
                    break;
                case "--sweep":
                    var sweep = new Dictionary<string, string[]>();
                    while (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        var part = args[++i].Split('=', 2);
                        if (part.Length != 2 || part[1].Length == 0) throw new ArgumentException($"Bad sweep spec '{args[i]}', expected key=v1,v2");
                        if (part[0] is not ("chunk" or "overlap" or "merge" or "k"))
                            throw new ArgumentException($"Unknown sweep key '{part[0]}'. Use chunk, overlap, merge or k.");
                        sweep[part[0]] = part[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    }
                    if (sweep.Count == 0) throw new ArgumentException("--sweep needs at least one key=v1,v2");
                    o.Sweep = sweep;
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{args[i]}'. Use --help.");
            }
        }

        o.Overrides = new Overrides(chunk, overlap, merge, topK, minScore, noCache);
        return o;
    }

    /// <summary>Every combination of the swept values, applied on top of the base overrides.</summary>
    public IEnumerable<Overrides> ExpandSweep()
    {
        if (Sweep is null) { yield return Overrides; yield break; }

        IEnumerable<Overrides> combos = [Overrides];
        foreach (var (key, values) in Sweep)
            combos = combos.SelectMany(c => values.Select(v => key switch
            {
                "chunk" => c with { ChunkSize = int.Parse(v, CultureInfo.InvariantCulture) },
                "overlap" => c with { Overlap = int.Parse(v, CultureInfo.InvariantCulture) },
                "merge" => c with { Merge = bool.Parse(v) },
                "k" => c with { TopK = int.Parse(v, CultureInfo.InvariantCulture) },
                _ => throw new ArgumentException(key),
            }));
        foreach (var c in combos) yield return c;
    }
}
