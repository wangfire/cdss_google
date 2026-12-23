using FluentAssertions;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.UnitTests;

public sealed class OverlappingIndexTermsTests
{
    // 仅验证索引表述的生成规则，不绑定生产索引中的具体疾病或节点。
    private static IndexNodeRuntime Node(int id, int parent, int level, string name) =>
        new(id, parent, level, name, null, name, null, [], [], "X00.0",
            level == 0 ? IndexNodeType.LeadTerm : IndexNodeType.Modifier,
            RedirectType.None, null, false, false, false, "Normal",
            [new(1, "X00.0", IcdCodeForm.Single, "X00.0", null, "X00", "X00.0", false)]);

    [Fact]
    public void NestedOverlap_PreservesIndependentQualifier()
    {
        var nodes = new[] { Node(1, 0, 0, "甲"), Node(2, 1, 1, "甲乙"),
            Node(3, 2, 2, "丙甲乙丁"), Node(4, 3, 3, "戊") };
        var map = OverlappingIndexTerms.Build(nodes.ToDictionary(n => n.SourceId));
        map["丙甲乙丁"].TargetId.Should().Be(3);
        map["戊丙甲乙丁"].TargetId.Should().Be(4);
        map.Should().NotContainKey("戊丙丁");
        map.Should().NotContainKey("甲甲乙丙甲乙丁");
    }

    [Fact]
    public void ConflictingChainsAndRestrictedAncestors_AreNotExpanded()
    {
        var nodes = new[] { Node(1, 0, 0, "甲"), Node(2, 1, 1, "甲乙"),
            Node(3, 0, 0, "乙"), Node(4, 3, 1, "甲乙"),
            Node(5, 1, 1, "甲丙") with { HasNec = true }, Node(6, 5, 2, "甲丙丁"),
            Node(7, 1, 1, "甲戊") with { DataQualityStatus = "Suspect" },
            Node(8, 1, 1, "甲己") with { NodeType = IndexNodeType.RelationConnector } };
        OverlappingIndexTerms.Build(nodes.ToDictionary(n => n.SourceId)).Should().BeEmpty();
    }
}
