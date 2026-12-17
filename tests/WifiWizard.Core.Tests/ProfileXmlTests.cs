using System.Xml.Linq;
using WifiWizard.Core.Profile;
using Xunit;

namespace WifiWizard.Core.Tests;

public class ProfileXmlTests
{
    private const string Sha1 = "73D0BD937B246218D097D693B2954EE1FDB1919A";
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
    private static ProfileTarget Target(string name) => ProfileTarget.UstuCorp(Sha1) with { ProfileName = name };

    private static XDocument CachedFixture(string name)
    {
        var doc = XDocument.Parse(Fixture(name));
        doc.Descendants(XName.Get("cacheUserData", O)).Single().Value = "true";
        // Сохраняем исходные снимки 8 декабря неизменными.
        var privacy = doc.Descendants(XName.Get("IdentityPrivacy", T)).Single();
        privacy.Value = "true";
        privacy.AddAfterSelf(new XElement(XName.Get("AnonymousIdentity", T), "anonymous"));
        return doc;
    }

    [Theory]
    [InlineData(true, "auto")]
    [InlineData(false, "manual")]
    public void Connection_mode_editor_changes_only_the_mode(bool automatic, string expected)
    {
        var source = ProfileXmlBuilder.Build(Target("USTU_CORP") with { AutoConnect = !automatic });
        var edited = ProfileXmlEditor.WithConnectionMode(source, automatic);
        Assert.Equal(expected, ProfileXmlReader.Parse(edited).ConnectionMode);
        var back = ProfileXmlEditor.WithConnectionMode(edited, !automatic);
        Assert.True(XNode.DeepEquals(XDocument.Parse(source).Root, XDocument.Parse(back).Root));
    }

    [Fact]
    public void Connection_mode_editor_inserts_missing_mode_after_connection_type()
    {
        var doc = ProfileXmlBuilder.BuildDocument(Target("USTU_CORP"));
        doc.Descendants().Single(e => e.Name.LocalName == "connectionMode").Remove();
        var edited = XDocument.Parse(ProfileXmlEditor.WithConnectionMode(doc.ToString(), automatic: false));
        var type = edited.Descendants().Single(e => e.Name.LocalName == "connectionType");
        var next = (XElement)type.NextNode!;
        Assert.Equal("connectionMode", next.Name.LocalName);
        Assert.Equal("manual", next.Value);
        Assert.Equal(type.Name.Namespace, next.Name.Namespace);
    }

    [Fact]
    public void Generated_profile_matches_campus_sample_with_cache_and_privacy()
    {
        var sample = CachedFixture("USTU_CORP-TTLS-correct.xml");
        var built = XDocument.Parse(ProfileXmlBuilder.Build(Target("USTU_CORP-TTLS-correct")));
        Assert.True(XNode.DeepEquals(sample.Root, built.Root), built.ToString());
    }

    [Fact]
    public void Wizard_profile_is_named_after_ssid()
    {
        var p = ProfileXmlReader.Parse(ProfileXmlBuilder.Build(ProfileTarget.UstuCorp(Sha1)));
        Assert.Equal("USTU_CORP", p.ProfileName);
        Assert.Equal("USTU_CORP", p.Ssid);
        Assert.True(p.IdentityPrivacy);
        Assert.True(p.HasExpectedAnonymousIdentity);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("anonymous ")]
    [InlineData("other-identity")]
    public void Missing_or_wrong_outer_identity_is_rejected_without_logging_it(string? value)
    {
        var target = ProfileTarget.UstuCorp(Sha1);
        var doc = ProfileXmlBuilder.BuildDocument(target);
        doc.Descendants(XName.Get("Phase1Identity", T)).Single()
            .SetElementValue(XName.Get("AnonymousIdentity", T), value);
        var p = ProfileXmlReader.Parse(doc.ToString());
        var mismatch = Assert.Single(ProfileVerifier.Verify(p, target).Mismatches);
        Assert.Contains("AnonymousIdentity", mismatch.Parameter);
        Assert.DoesNotContain("other-identity", mismatch.ToString());
        Assert.DoesNotContain("other-identity", p.ToString());
    }

    [Fact]
    public void Former_profile_requires_a_privacy_update()
    {
        var doc = CachedFixture("windows-readback-correct.xml");
        doc.Descendants(XName.Get("IdentityPrivacy", T)).Single().Value = "false";
        doc.Descendants(XName.Get("AnonymousIdentity", T)).Remove();
        var result = ProfileVerifier.Verify(doc.ToString(), Target("USTU_CORP-TTLS-correct"));
        Assert.False(result.IsValid);
        Assert.Equal(2, result.Mismatches.Count);
    }

    [Theory]
    [InlineData(false, "manual")]
    [InlineData(true, "auto")]
    public void Generated_profile_round_trips_and_verifies(bool autoConnect, string mode)
    {
        var t = ProfileTarget.UstuCorp(Sha1) with { AutoConnect = autoConnect };
        var xml = ProfileXmlBuilder.Build(t);
        Assert.Equal(mode, ProfileXmlReader.Parse(xml).ConnectionMode);
        var v = ProfileVerifier.Verify(xml, t);
        Assert.True(v.IsValid, string.Join("\n", v.Mismatches));
    }

    [Fact]
    public void Omitted_connection_mode_in_infrastructure_profile_means_automatic()
    {
        var manual = ProfileTarget.UstuCorp(Sha1);
        var automatic = manual with { AutoConnect = true };
        var profile = ProfileXmlBuilder.BuildDocument(automatic);
        profile.Root!.Element(XName.Get("connectionMode", W))!.Remove();
        var xml = profile.ToString();

        Assert.True(ProfileVerifier.Verify(xml, automatic).IsValid);
        var mismatch = Assert.Single(ProfileVerifier.Verify(xml, manual).Mismatches);
        Assert.Equal("Режим подключения", mismatch.Parameter);
        Assert.Equal("auto", mismatch.Actual);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("")]
    [InlineData("automatic")]
    public void Automatic_target_rejects_wrong_explicit_connection_mode(string mode)
    {
        var t = ProfileTarget.UstuCorp(Sha1) with { AutoConnect = true };
        var profile = ProfileXmlBuilder.BuildDocument(t);
        profile.Root!.Element(XName.Get("connectionMode", W))!.Value = mode;

        var mismatch = Assert.Single(ProfileVerifier.Verify(profile.ToString(), t).Mismatches);
        Assert.Equal("Режим подключения", mismatch.Parameter);
        Assert.Equal("auto", mismatch.Expected);
        Assert.Equal(mode, mismatch.Actual);
    }

    [Theory]
    [InlineData("USTU_CORP-TTLS-correct.xml", "USTU_CORP-TTLS-correct")]
    [InlineData("windows-readback-correct.xml", "USTU_CORP-TTLS-correct")]
    public void Correct_samples_pass_verification_with_cache_enabled(string file, string name)
    {
        var v = ProfileVerifier.Verify(CachedFixture(file).ToString(), Target(name));
        Assert.True(v.IsValid, string.Join("\n", v.Mismatches));
    }

    [Theory]
    [InlineData("41", "USTU_CORP", "A")]
    [InlineData("ZZ", "USTU_CORP", null)]
    [InlineData(null, "USTU_CORP ", "USTU_CORP ")]
    [InlineData("555354555F434F5250", "Other", "USTU_CORP")]
    public void Ssid_uses_windows_byte_precedence(string? hex, string name, string? expected)
    {
        var doc = CachedFixture("windows-readback-correct.xml");
        var ssid = doc.Descendants(XName.Get("SSID", W)).Single();
        ssid.SetElementValue(XName.Get("hex", W), hex);
        ssid.SetElementValue(XName.Get("name", W), name);
        var profile = ProfileXmlReader.Parse(doc.ToString());
        Assert.Equal(expected, profile.Ssid);
        Assert.Equal(expected == "USTU_CORP",
            ProfileVerifier.Verify(profile, Target("USTU_CORP-TTLS-correct")).IsValid);
    }

    [Fact]
    public void Windows_readback_reads_all_values()
    {
        var p = ProfileXmlReader.Parse(Fixture("windows-readback-correct.xml"));
        Assert.Equal("USTU_CORP", p.Ssid);
        Assert.Equal(["wifi.ulstu.ru"], p.ServerNames);
        Assert.Equal(["73 D0 BD 93 7B 24 62 18 D0 97 D6 93 B2 95 4E E1 FD B1 91 9A"], p.TrustedRootCAHashes);
        Assert.True(p.DisablePrompt);
        Assert.False(p.CacheUserData);
        Assert.True(p.Phase2Pap);
        Assert.Equal(21, p.EapType);
        Assert.Equal(311, p.EapAuthorId);
    }

    [Fact]
    public void Ssid_is_read_from_hex_when_name_is_absent()
    {
        var doc = XDocument.Parse(Fixture("windows-readback-correct.xml"));
        doc.Descendants(XName.Get("SSID", "http://www.microsoft.com/networking/WLAN/profile/v1"))
            .Elements(XName.Get("name", "http://www.microsoft.com/networking/WLAN/profile/v1")).Remove();
        Assert.Equal("USTU_CORP", ProfileXmlReader.Parse(doc.ToString()).Ssid);
    }

    [Fact]
    public void Wrong_sample_fails_only_on_thumbprint()
    {
        var v = ProfileVerifier.Verify(CachedFixture("USTU_CORP-TTLS-wrong.xml").ToString(), Target("USTU_CORP-TTLS-wrong"));
        var m = Assert.Single(v.Mismatches);
        Assert.Contains("TrustedRootCAHash", m.Parameter);
        Assert.Equal("72 D0 BD 93 7B 24 62 18 D0 97 D6 93 B2 95 4E E1 FD B1 91 9A", m.Actual);
    }

    [Fact]
    public void Other_profile_name_is_a_mismatch()
    {
        var v = ProfileVerifier.Verify(CachedFixture("USTU_CORP-TTLS-correct.xml").ToString(), ProfileTarget.UstuCorp(Sha1));
        Assert.Equal("Имя профиля", Assert.Single(v.Mismatches).Parameter);
    }

    // ---- отклонение испорченных профилей (ТЗ п. 10.1) ----

    private const string W = "http://www.microsoft.com/networking/WLAN/profile/v1";
    private const string O = "http://www.microsoft.com/networking/OneX/v1";
    private const string E = "http://www.microsoft.com/provisioning/EapCommon";
    private const string T = "http://www.microsoft.com/provisioning/EapTtlsConnectionPropertiesV1";

    public static TheoryData<string, string> Mutations => new()
    {
        { "no thumbprint", "TrustedRootCAHash" },
        { "two thumbprints", "TrustedRootCAHash" },
        { "PEAP instead of TTLS", "Метод EAP (Type)" },
        { "prompt allowed", "DisablePrompt" },
        { "auto connection", "Режим подключения" },
        { "cache credentials", "Кэширование учётных данных" },
        { "other server", "ServerNames" },
        { "MSCHAPv2 instead of PAP", "Внутренний метод" },
        { "WPA2PSK", "Тип безопасности" },
        { "machine auth", "Режим 802.1X" },
        { "identity privacy", "Конфиденциальность идентификации" },
    };

    [Theory]
    [MemberData(nameof(Mutations))]
    public void Damaged_profile_is_rejected(string mutation, string expectedParameter)
    {
        var doc = CachedFixture("windows-readback-correct.xml");
        XElement One(string ns, string name) => doc.Descendants(XName.Get(name, ns)).Single();
        switch (mutation)
        {
            case "no thumbprint": One(T, "TrustedRootCAHash").Remove(); break;
            case "two thumbprints":
                One(T, "TrustedRootCAHash").AddAfterSelf(new XElement(XName.Get("TrustedRootCAHash", T),
                    "52 B4 68 71 B2 CB ED 36 1B E0 43 FC 70 76 96 D9 71 C7 D5 6A"));
                break;
            case "PEAP instead of TTLS": One(E, "Type").Value = "25"; break;
            case "prompt allowed": One(T, "DisablePrompt").Value = "false"; break;
            case "auto connection": One(W, "connectionMode").Value = "auto"; break;
            case "cache credentials": One(O, "cacheUserData").Value = "false"; break;
            case "other server": One(T, "ServerNames").Value = "wifi.ulstu.ru;evil.example"; break;
            case "MSCHAPv2 instead of PAP":
                One(T, "PAPAuthentication").ReplaceWith(new XElement(XName.Get("MSCHAPv2Authentication", T)));
                break;
            case "WPA2PSK": One(W, "authentication").Value = "WPA2PSK"; break;
            case "machine auth": One(O, "authMode").Value = "machine"; break;
            case "identity privacy": One(T, "IdentityPrivacy").Value = "false"; break;
        }

        var v = ProfileVerifier.Verify(doc.ToString(), Target("USTU_CORP-TTLS-correct"));
        Assert.False(v.IsValid);
        Assert.Contains(v.Mismatches, x => x.Parameter.Contains(expectedParameter));
    }

    [Fact]
    public void Missing_autoswitch_is_accepted_as_default_false()
    {
        var doc = CachedFixture("windows-readback-correct.xml");
        doc.Descendants(XName.Get("autoSwitch", W)).Remove();
        Assert.True(ProfileVerifier.Verify(doc.ToString(), Target("USTU_CORP-TTLS-correct")).IsValid);
    }

    [Fact]
    public void Missing_cache_setting_is_accepted_as_default_true()
    {
        var doc = CachedFixture("windows-readback-correct.xml");
        doc.Descendants(XName.Get("cacheUserData", O)).Remove();
        Assert.True(ProfileVerifier.Verify(doc.ToString(), Target("USTU_CORP-TTLS-correct")).IsValid);
    }

    [Theory]
    [InlineData("<oops")]
    [InlineData("<root/>")]
    public void Not_a_profile_throws_invalid_data(string xml) =>
        Assert.Throws<InvalidDataException>(() => ProfileXmlReader.Parse(xml));

    // ---- отпечаток ----

    [Theory]
    [InlineData("73 d0 bd 93 7b 24 62 18 d0 97 d6 93 b2 95 4e e1 fd b1 91 9a")]
    [InlineData("73:D0:BD:93:7B:24:62:18:D0:97:D6:93:B2:95:4E:E1:FD:B1:91:9A")]
    [InlineData("73D0BD937B246218D097D693B2954EE1FDB1919A")]
    public void Thumbprint_is_normalized(string input) => Assert.Equal(Sha1, Thumbprint.Normalize(input));

    [Theory]
    [InlineData("73D0")]
    [InlineData("ZZD0BD937B246218D097D693B2954EE1FDB1919A")]
    [InlineData("")]
    public void Bad_thumbprint_is_rejected(string input) =>
        Assert.Throws<FormatException>(() => Thumbprint.Normalize(input));

    [Fact]
    public void Thumbprint_profile_format_has_spaced_bytes() =>
        Assert.Equal("73 D0 BD 93 7B 24 62 18 D0 97 D6 93 B2 95 4E E1 FD B1 91 9A", Thumbprint.ToProfileFormat(Sha1));
}
