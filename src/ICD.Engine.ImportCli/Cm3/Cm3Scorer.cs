namespace ICD.Engine.ImportCli.Cm3;

/// <summary>评分明细只包含脱敏标识和操作证据位置，不携带病历正文。</summary>
public sealed record Cm3Detail(string RecordId, string Scope, Cm3Expected? Target, Cm3Operation? Actual,
    bool Comparable, int? Rank, bool Definite, bool? PathHit, string Outcome, string? Reason)
{
    public bool Matched => Scope == "operations" && Target?.Performed == true && Actual != null;
    public bool Correct => Comparable && Definite && Rank == 1;
    public bool NeedsReview => Outcome is not ("明确正确" or "清单已覆盖" or "无需提取") || PathHit == false;
}

public sealed class Cm3Result
{
    public List<Cm3Detail> Details { get; } = [];
    public int Expected { get; internal set; }
    public int Predicted { get; internal set; }
    public int Matched => Details.Count(x => x.Matched);
    public int Missed => Expected - Matched;
    public int Extra => Predicted - Matched;
    public int Comparable => Details.Count(x => x.Comparable);
    public int Definite => Details.Count(x => x.Definite && x.Comparable);
    public int Correct => Details.Count(x => x.Correct);
    public int Top1 => Details.Count(x => x.Rank == 1);
    public int Top5 => Details.Count(x => x.Rank <= 5);
    public int AnyHit => Details.Count(x => x.Rank != null || x.Outcome == "清单已覆盖");
    public int PathTotal => Details.Count(x => x.PathHit != null);
    public int PathHit => Details.Count(x => x.PathHit == true);
    public int ExactRecords { get; internal set; }
    public int EvaluableRecords { get; internal set; }
}

/// <summary>以记录为界逐项对齐。人工编码只在完成配对后参与判分。</summary>
public static class Cm3Scorer
{
    public static Cm3Result Score(Cm3Record[] records, Cm3Label[] labels, Cm3Prediction[] predictions)
    {
        Cm3Dataset.Validate(records, labels, predictions);
        var expected = labels.ToDictionary(l => l.RecordId);
        var actual = predictions.ToDictionary(p => p.RecordId);
        var result = new Cm3Result();
        foreach (var record in records)
        {
            var label = expected[record.RecordId];
            var prediction = actual[record.RecordId];
            if (label.Scope == "codes")
                ScoreCodes(result, label, prediction);
            else
                ScoreOperations(result, label, prediction);
        }
        return result;
    }

    // 只有去重码清单时只评覆盖，绝不以编码数代替手术次数或推断操作级排名。
    private static void ScoreCodes(Cm3Result result, Cm3Label label, Cm3Prediction prediction)
    {
        var candidates = prediction.Operations.SelectMany(o => o.Candidates)
            .DistinctBy(c => c.Code).ToDictionary(c => c.Code);
        foreach (var target in label.Operations)
        {
            bool verified = label.Version == "CM3";
            Cm3Candidate? found = null;
            bool hit = verified && candidates.Remove(target.Codes[0], out found);
            var evidence = found == null ? null : new Cm3Operation("", [found]);
            result.Details.Add(new(label.RecordId, label.Scope, target, evidence, verified, null, false, null,
                !verified ? "版本未核实" : hit ? "清单已覆盖" : "清单未覆盖", prediction.Reason));
        }
        if (label.Version == "CM3")
            foreach (var candidate in candidates.Values)
                result.Details.Add(new(label.RecordId, label.Scope, null, new("", [candidate]), false, null,
                    false, null, "清单外候选", "缺乏逐项标注，不判操作误提"));
    }

    private static void ScoreOperations(Cm3Result result, Cm3Label label, Cm3Prediction prediction)
    {
        var targets = label.Operations.Where(o => o.Performed).ToArray();
        result.Expected += targets.Length;
        result.Predicted += prediction.Operations.Length;
        var available = prediction.Operations.ToList();
        var start = result.Details.Count;

        // 同名但在不同位置明确未实施的操作，不能用其证据给已实施项计分。
        var negatives = label.Operations.Where(t => !t.Performed).ToArray();
        var ambiguous = false;
        // 先锁定同名且区间相同的操作，再按唯一术名补配，避免无位置的标签抢占有位置的预测。
        foreach (var group in targets.GroupBy(t => t.Name.Trim(), StringComparer.Ordinal))
        {
            var remaining = group.ToList();
            var cancelled = negatives.Where(t => t.Name.Trim() == group.Key).ToArray();
            var options = available.Where(o => o.Name.Trim() == group.Key &&
                !cancelled.Any(t => t.Start != null && t.Start == o.Start && t.Length == o.Length)).ToList();
            foreach (var target in group.Where(t => t.Start.HasValue))
            {
                var same = options.Where(o => o.Start == target.Start && o.Length == target.Length).ToArray();
                if (same.Length == 1 && group.Count(t => t.Start == target.Start && t.Length == target.Length) == 1)
                    Pair(target, same[0]);
            }
            if (remaining.Count == 1 && options.Count == 1 && cancelled.Length == 0)
                Pair(remaining[0], options[0]);

            // 未能唯一对齐时保留双方明细，暂不纳入准确率、召回率或整份一致率。
            if (remaining.Count > 0 && options.Count > 0)
            {
                ambiguous = true;
                result.Expected -= remaining.Count;
                result.Predicted -= options.Count;
                foreach (var target in remaining) Pending(target, null);
                foreach (var op in options)
                {
                    Pending(null, op);
                    available.Remove(op);
                }
            }
            else
                foreach (var target in remaining)
                    result.Details.Add(Judge(label, target, null, prediction.Reason));

            void Pending(Cm3Expected? target, Cm3Operation? op) =>
                result.Details.Add(new(label.RecordId, label.Scope, target, op, false, null, false,
                    null, "配对待核", "同名操作无法唯一配对"));

            void Pair(Cm3Expected target, Cm3Operation operation)
            {
                result.Details.Add(Judge(label, target, operation, operation.Reason));
                remaining.Remove(target);
                options.Remove(operation);
                available.Remove(operation);
            }
        }

        foreach (var extra in available)
        {
            var excluded = negatives.FirstOrDefault(t => t.Name.Trim() == extra.Name.Trim());
            result.Details.Add(new(label.RecordId, label.Scope, excluded, extra, false, null, false, null,
                excluded is null ? "多提或重复" : "未实施误提", extra.Reason));
        }
        if (result.Details.Count == start)
            result.Details.Add(new(label.RecordId, label.Scope, null, null, false, null, false, null,
                "无需提取", prediction.Reason));

        // 完全一致按一份记录计，漏项、多项、未决候选均不通过。无人工可比码时不报编码正确率。
        if (!ambiguous && label.Version == "CM3" && targets.All(t => t.Codes.Length > 0))
        {
            result.EvaluableRecords++;
            if (available.Count == 0 && result.Details.GetRange(start, result.Details.Count - start)
                .All(d => d.Correct || d.Outcome == "无需提取"))
                result.ExactRecords++;
        }
    }

    private static Cm3Detail Judge(Cm3Label label, Cm3Expected target, Cm3Operation? op, string? reason)
    {
        var comparable = label.Version == "CM3" && target.Codes.Length > 0;
        var candidates = op?.Candidates ?? [];
        var codes = candidates.Select(c => c.Code).Distinct(StringComparer.Ordinal).ToArray();
        var rank = comparable ? Array.FindIndex(codes, target.Codes.Contains) : -1;
        var definite = op?.Complete == true && codes.Length == 1;
        bool? pathHit = null;
        if (comparable && target.Paths is { Length: > 0 } paths)
        {
            // 多个允许编码各绑一条路径，防止把编码甲和路径乙拼成一次成功命中。
            pathHit = candidates.Any(c => c.Path != null && target.Codes.Contains(c.Code) &&
                paths.Where((_, i) => target.Codes.Length == 1 || target.Codes[i] == c.Code)
                    .Any(p => p.SequenceEqual(c.Path)));
        }
        string outcome = op is null ? "漏提" : !comparable ? "编码不可比" : !op.Complete ? "检索未完成" :
            codes.Length == 0 ? "未出码" : rank < 0 ? "编码不符" : definite ? "明确正确" : "多候选命中";
        return new(label.RecordId, label.Scope, target, op, comparable, rank < 0 ? null : rank + 1,
            definite, pathHit, outcome, reason);
    }
}
