using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Infrastructure.Agents.Services;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentToolReleasesTests
{
    // One line for each version of a tool, never changed: the flows of the users were written on it. A tool that changes gets a new version, in a new class next to the old one,
    // and a new line here. A line goes away only with its class, once no flow uses that version any more.
    private static readonly Dictionary<string, string> Published = new(StringComparer.Ordinal)
    {
        ["activities.list@1"] = "8a3a7923396f24dc009037286df6331829e37f6ef1b411ac0aa68c11bf637e36",
        ["alloggiati.receipt.fetch@1"] = "16d285614df57b45fa48011894a05cb9b4ff9d54a6342b483a54718327649d7d",
        ["bookings.arrivals@1"] = "ddb7090a5f7c79ba2959e966f7510dafedda02407c8286e6aba8355fa963e0b7",
        ["bookings.create@1"] = "1387de699482af9242839a1d57856c9c423b2791159afdfce33d54957dbec7d2",
        ["bookings.get@1"] = "3a690cd0e8e45c1253e3de8c1aa5a8024542c68d997c3ac47f404f55d6c869ab",
        ["bookings.list@1"] = "75d51a00055e447a4de7947f93fee69651cbfe7377f090a7e76207b3566e6145",
        ["bookings.quote@1"] = "f0a05306e529cfa3f07638b052c1c2ea68cf717b08a7d2ff73da9380fb8e5723",
        ["bookings.search@1"] = "e38b49f99f48d30a9aab92b843f9bc29a3ffac0d7e24f4c362a6291f38c14476",
        ["calendar.availability@1"] = "7f99beb08c9fb4c6ef173ccba193743f27269390c8513ba1b2ce4774a84b09c4",
        ["calendar.apply_rules@1"] = "992e7d2e5175f5fd30885eb7114eedd356c42d709b06a7351146b14cb80d7b49",
        ["calendar.outlook@1"] = "7eb7b5f3aa6a8478eda47050a1ef03b4d445cb27db55788ff431456a6054b99a",
        ["calendar.propose_rules@1"] = "07ee6b651ad162863bb4fb7d555ccbb10d7ff38f073e405b58407f508ff5c74e",
        ["cleaning.ask_proof@1"] = "79eed01510ce100e90681d083f6e610cbadc22f700ccb1695906d1af1b09a88c",
        ["cleaning.find_window@1"] = "3a4754f355d6ae4e288a5ca24514bf6d2d9b253b2772c81fcc4d851166ca4c8e",
        ["cleaning.move@1"] = "f9be97392e721bb8f26b211c659fe2afd9e83f133630fd6faea5411a9d3cd732",
        ["cleaning.proof@1"] = "6bd828a3b7df9541daaf2bbb921ebfafa60ff735684fb97e9110a63bf7930fa7",
        ["cleaning.status@1"] = "953941861958569a5f8dc1ffa4e53f001e39dda12fbd294331f3eb8d539d608a",
        ["compliance.expected@1"] = "141eea6028b8b89d8d725cf85a5b31a527265475393c28b1f35ed60093b8c22a",
        ["compliance.proof.attach@1"] = "062de9a7dde03089a9f40f05cec69ae994c1c822307c387dbcffc4f279b89e37",
        ["compliance.reconcile@1"] = "498cf49bf9c48bdb40787d72fb2819561b8a5e0bcd0442b54d23868e1592d6ed",
        ["guests.house_info@1"] = "cafc23d16114f20b50c081b9f4ffdc03c352b855ee4e6f7b570e91545478dae6",
        ["guests.read_message@1"] = "3a8711de794cb9a2995b8cf9e5b127f31105e112b64980fccb20e14a194a465a",
        ["guests.reply@1"] = "49efea69d1c7168d0b42a4ff58d610e5b074d84023fc82e6f79dff9cd25587c3",
        ["guests.requests@1"] = "c814bd473699bdfe6caef1c1a68540c154e01c50327540d1cbba7da9afe5e8cd",
        ["guests.send_house_notice@1"] = "1ab75c448ef3e1a1fd2a7e4d1052ffbc011068c4c5f00b5360abb016192031eb",
        ["guide.save_section@1"] = "339d52a954f1a914fa2af4a20f3ef8c38917c76b4e79b4d64d93444ed95f5f48",
        ["guide.status@1"] = "08250198bc882c4a4b9afe4f3274bbec5197fd24b447aa44b57f09788c2d6e1f",
        ["help.search@1"] = "fcadd9048633e9544c049ff40985573fad697b2df11b3607d30ed169294781b4",
        ["istat.month.handover@1"] = "7be8875952fe0de1c4e5df5c310f66c5bdd75d325ecee796c9c1f8dcf6c3e1e6",
        ["istat.month.routes@1"] = "211bf92c6915ae362648cab3fe5b069be853da94c88985e5225507b5beb1f5e6",
        ["istat.month.send@1"] = "d7a12ac2db53d4360386b3a67875c2784a94d808ad2bcaae5c190b0f1ac6985e",
        ["istat.outcome.fetch@1"] = "00f6396c68b5ab56e3ee2cd851eb3907b5c67e992ca6c4dbf4044680d2755621",
        ["istat.receipt.fetch@1"] = "84796bb325e906a35621c947c594ac981f164d770dedd4bf6ee2181312c10e6d",
        ["owners.list@1"] = "bf722a7d81a2c40588fb599b04cf28b89af516a98c564565f36feae7943e69e6",
        ["owners.payments@1"] = "43bc46fd2baa19c3f2c4a8d37329c04ed78d7364a8e03538b11fe0ef34de19a1",
        ["owners.report@1"] = "1efe79dd0209a77a18ed0f45b29b20cb0afffda854f1ec1d02a85474e4211a17",
        ["owners.statement@1"] = "93ee7ddc0511792302e06534010577a9869f08b8fd78a57fd243c84a3899a24e",
        ["portal.read@1"] = "99e81e404ac986ca666832a146e8e200dfbd475b22537a75cdd699c8249b042a",
        ["portal.submit@1"] = "484c4de11af4be50f64607f9a251f7b4e536d1acd415ccbdaea0bf3eae6c083d",
        ["pricing.apply@1"] = "f61a12b67700fff00474a59ea69e818409d18f94eb26e232b5d565f1fcc0c31d",
        ["pricing.propose@1"] = "f11cbd76bf9e6a1a20ed7cb0ed91278515dfccd0391733bf3766f354f56f0875",
        ["pricing.set_stay_discounts@1"] = "cdef963e9494ae9d84a0d036786aaa541c930b4e15a8fc064d80212c04a493b2",
        ["pricing.stay_discounts@1"] = "b55bfe0de35f35412f69bb3027badf8477d958255f9b3cfa8dd9db121eb25061",
        ["properties.create@1"] = "1dcfec56568e992d8713fcc5c9ce3776a303a6c6a80b7d9252c902c9fee1568d",
        ["properties.get@1"] = "e526b4934bd65cb57c1cfb4d95119136f085a55dea00b01ae0ae5f9dfb754e72",
        ["properties.list@1"] = "24ce6e77ec2b7117e407bd2f52db05a3be91bfce5e59f6ad587d7f4fc3c81998",
        ["properties.missing@1"] = "828b5b26dd926c573066345a4352c820756acf0bb0a094b246a39a39325091e3",
        ["properties.publish@1"] = "5d4fb33d99cfdfb3f3da2c9935cbcefaf4f059be5c43761940fb7f4388d0152b",
        ["properties.read_document@1"] = "e982f6c9d27e3683218c639803e05750751c883146c746de2d5ce4f0d65e98b2",
        ["properties.set_cin@1"] = "5eb1e5d8363e48c8d03db84d3a9362bc8b457c5f7e8845ff4e898e3181e0bc76",
        ["properties.update@1"] = "dc93b677ee593e7c6539d89a1e2978a6de6aa4f1f0b1017d38b4e3bc8acd29cc",
        ["stays.check_change@1"] = "76db9a260be1a74fd48bc8757e51ecdcc98a9581904c353742059b5bdb9e54b0",
        ["stays.offer_change@1"] = "006d36b03c1a0226cb4571d9f0463811b86661588bd98c9bb74c3eaf21edcb94",
        ["stays.say_not_possible@1"] = "571c3603515efe9a3505f16a076028e09ec27b916d9121ac96f1abc1ab6555bc",
        ["supplier.accept_offer@1"] = "d6b0c1a0b540157768dc1fc1ab3c6755fd80f69b2ffd316c71c52b014ed3ca83",
        ["supplier.decline_offer@1"] = "e4ac9768500e47b5ba1802ffd076861a94c0f4717a2536d2d8f718abf3b17221",
        ["supplier.payment.prepare@1"] = "a9651c3a5c975cb3dc3aba7e239915486552fd5b0d44c63108b8313d4acf63d4",
        ["supplier.remind@1"] = "f353ba10f3f2c9414eb42dc4829d7089b2dc79e30892da54fd2441e954e2e29c",
        ["supplier.replace@1"] = "a02d9499957763c3138cea6505cacd1d1043e9fb2eb6fd7b2429c2d91b33a2c8",
        ["supplier.request@1"] = "ac0490efe29a66fcc396852124d0a2f7ed642924540bbd28c05ff6b3401d75de",
        ["supplier.requests@1"] = "44a3f31e9e62d864c2cc3fad9e88db790694e4a49c74f2799a5660db9911a733",
        ["marketing.audiences@1"] = "3aec668da05e45fabdbcd804f41ee80ade53e2b2a98b1a6134ecd1b14f7dcfd2",
        ["marketing.campaigns@1"] = "bef5422c12772464bac8617ec8b9a53de97f4fd353ab4c5dee9bc5e31b7dd090",
        ["marketing.prepare_campaign@1"] = "f7d4543d1b4c35206ddab111ca66f79800f505da9a1084c099a245d2c6c88537",
        ["revenue.strategy@1"] = "edf60cb0ab5fbcb026e630e0b07d5ec08bed814181111ee0b37a2323b685bed5",
    };

    public static TheoryData<string> Tools() => [.. AgentParts.Tools.Select(KeyOf)];

    [Theory]
    [MemberData(nameof(Tools))]
    public void Tool_IsTheOnePublishedWithItsVersion(string key)
    {
        var tool = Find(key);
        var fingerprint = AgentToolContract.FingerprintOf(tool);

        Assert.True(
            Published.TryGetValue(key, out var published),
            $"{key} is new: publish it with the line\n        [\"{key}\"] = \"{fingerprint}\",");
        Assert.True(
            published == fingerprint,
            $"{key} no longer is what the flows were written on (input, effect, permission, flag or confirmation). Leave this version as it was and write version {tool.Version + 1} in a new "
            + $"class next to it, with its «Adesso puoi…».");
    }

    [Fact]
    public void PublishedVersions_AreStillThere()
    {
        var gone = Published.Keys.Except(AgentParts.Tools.Select(KeyOf), StringComparer.Ordinal).ToList();

        Assert.True(gone.Count == 0, "Versions some flows may still use were removed: " + string.Join(", ", gone));
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public void Tool_SaysWhatItIsAndWhatIsNew_InBothLanguages(string key)
    {
        var tool = Find(key);
        var name = AgentTextKeys.Pascal(tool.Name);
        foreach (var language in new[] { "it", "en" })
        {
            foreach (var text in new[] { $"AgentTool{name}", $"AgentTool{name}Detail", $"AgentToolNews{name}V{tool.Version}" })
                Assert.False(string.IsNullOrWhiteSpace(AgentParts.Text(text, language)), $"{text} has no words in {language}.");
        }

        Assert.StartsWith("Adesso puoi ", AgentParts.Text($"AgentToolNews{name}V{tool.Version}", "it"), StringComparison.Ordinal);
        Assert.StartsWith("Now you can ", AgentParts.Text($"AgentToolNews{name}V{tool.Version}", "en"), StringComparison.Ordinal);
        Assert.NotEqual(AgentParts.Text($"AgentTool{name}Detail", "it"), AgentParts.Text($"AgentTool{name}Detail", "en"));
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public void Tool_RefusesWhatItDoesNotKnow_AndAsksForAPermission(string key)
    {
        var tool = Find(key);
        using var schema = JsonDocument.Parse(tool.InputSchema);

        Assert.Equal("object", schema.RootElement.GetProperty("type").GetString());
        Assert.False(schema.RootElement.GetProperty("additionalProperties").GetBoolean(), $"{key} would ignore a field the AI made up instead of refusing it.");
        Assert.False(string.IsNullOrWhiteSpace(tool.Permission));
        Assert.InRange(tool.Description.Length, 20, 600);
        Assert.Matches("^[a-z]+(?:\\.[a-z_]+){1,2}$", tool.Name);
    }

    // Every tool that writes to somebody outside goes through the rule of the confirmations: a reading never does.
    [Fact]
    public void ToolsThatMoveMoneyOrDeleteForGood_AlwaysAskThePerson()
    {
        var alone = AgentParts.Tools
            .Where(tool => tool.Effect == AgentToolEffect.SensitiveWrite && tool.Confirmation != AgentConfirmation.Always)
            .Select(KeyOf);

        Assert.Empty(alone);
    }

    [Fact]
    public void EveryToolOfTheApplication_IsRegisteredOnce()
    {
        var written = typeof(AgentToolReleases).Assembly.GetTypes().Concat(typeof(Program).Assembly.GetTypes())
            .Where(type => type is { IsAbstract: false, IsInterface: false } && typeof(IAgentTool).IsAssignableFrom(type))
            .Select(type => type.Name)
            .Order(StringComparer.Ordinal);

        Assert.Equal(written, AgentParts.ToolTypes.Select(type => type.Name).Order(StringComparer.Ordinal));
        Assert.Equal(AgentParts.Tools.Count, AgentParts.Tools.Select(KeyOf).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Fingerprint_FollowsWhatACallNeeds_NotTheExplanations()
    {
        var tool = Sample("""{"type":"object","properties":{"day":{"type":"string","description":"The day."}},"additionalProperties":false}""");
        var same = Sample("""{ "additionalProperties": false, "type": "object", "properties": { "day": { "description": "Which day.", "type": "string" } } }""") with { Description = "Other words." };

        Assert.Equal(AgentToolContract.FingerprintOf(tool), AgentToolContract.FingerprintOf(same));

        AgentToolDescriptor[] others =
        [
            Sample("""{"type":"object","properties":{"day":{"type":"string"},"hour":{"type":"string"}},"additionalProperties":false}"""),
            Sample("""{"type":"object","properties":{"day":{"type":"string"}},"required":["day"],"additionalProperties":false}"""),
            tool with { Effect = AgentToolEffect.ExternalSend },
            tool with { Permission = HostPermissions.ServiceRequestWrite },
            tool with { FeatureFlag = "Other" },
            tool with { Confirmation = AgentConfirmation.Always },
        ];
        Assert.All(others, other => Assert.NotEqual(AgentToolContract.FingerprintOf(tool), AgentToolContract.FingerprintOf(other)));
    }

    // A field called "description" is a value of the tool, not an explanation of its schema.
    [Fact]
    public void Fingerprint_SeesAFieldCalledDescription()
    {
        var without = Sample("""{"type":"object","properties":{},"additionalProperties":false}""");
        var with = Sample("""{"type":"object","properties":{"description":{"type":"string"}},"additionalProperties":false}""");

        Assert.NotEqual(AgentToolContract.FingerprintOf(without), AgentToolContract.FingerprintOf(with));
    }

    private static AgentToolDescriptor Sample(string schema) => new("sample.tool", 1, AgentToolEffect.Read, "property.read", null, schema, AgentConfirmation.Never, "A sample.");

    private static AgentToolDescriptor Find(string key) => AgentParts.Tools.Single(tool => KeyOf(tool) == key);

    private static string KeyOf(AgentToolDescriptor tool) => $"{tool.Name}@{tool.Version}";
}
