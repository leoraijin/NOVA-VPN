using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using NovaVpn;
class MultiServerSettingsTests
{
    static int count;
    static void Check(bool value) { if(!value) throw new Exception("Assertion " + (count+1)); count++; }
    static T Roundtrip<T>(T value) { using(var stream=new MemoryStream()) { var codec=new DataContractJsonSerializer(typeof(T));codec.WriteObject(stream,value);stream.Position=0;return (T)codec.ReadObject(stream); } }
    static bool Refuses(Action action) { try { action();return false; } catch(Exception) { return true; } }
    static void Main(string[] args)
    {
        var settings=new MultiServerSettings { Revision=7,DefaultProfileId="fr",Rules=new List<MultiServerRuleRecord> {
            new MultiServerRuleRecord {ApplicationPath=@"C:\Apps\ChatGPT.exe",Target="Profile",ProfileId="us"},
            new MultiServerRuleRecord {Domain="example.com",IncludeSubdomains=true,Target="Direct"} } };
        var routes=new RoutingSettings {MultiServer=settings};
        var restored=Roundtrip(routes);
        Check(restored.MultiServer.DefaultProfileId=="fr");
        Check(restored.MultiServer.Rules[0].ProfileId=="us");
        Check(restored.MultiServer.Revision==7);
        Check(restored.MultiServer.Compile(new[]{"fr","us"}).Decide(@"C:\Apps\ChatGPT.exe",null).Effective.ProfileId=="us");
        Check(restored.MultiServer.Compile(new[]{"fr"}).Decide(@"C:\Apps\ChatGPT.exe",null).Reason=="missing-profile");
        var clone=RoutingOverlayService.Clone(routes);
        settings.Rules[0].ProfileId="changed";
        Check(clone.MultiServer.Rules[0].ProfileId=="us");
        Check(!object.ReferenceEquals(clone.MultiServer.Rules,routes.MultiServer.Rules));
        Check(Roundtrip(new RoutingSettings()).MultiServer==null);
        var claude = clone.MultiServer.Copy();
        claude.SecondaryProfileId = "us";
        claude.ClaudeViaSecondary = true;
        claude.Rules.Add(new MultiServerRuleRecord { Domain = "api.anthropic.com", Target = "Direct" });
        claude.Rules.Add(new MultiServerRuleRecord { Domain = "blocked.claude.ai", Target = "Block" });
        var claudeRestored = Roundtrip(new RoutingSettings { MultiServer = claude }).MultiServer;
        var available = new[] { "fr", "us", "jp" };
        var policy = claudeRestored.Compile(available);
        Check(claudeRestored.ClaudeViaSecondary && claudeRestored.Rules[2].Target == "Direct");
        Check(policy.Decide(null, "claude.ai").Effective.ProfileId == "us");
        Check(policy.Decide(null, "api.anthropic.com").Effective.ProfileId == "us");
        Check(policy.Decide(null, "platform.claude.com").Effective.ProfileId == "us");
        Check(policy.Decide(null, "files.claudeusercontent.com").Effective.ProfileId == "us");
        Check(policy.Decide(null, "blocked.claude.ai").Effective.Kind == ServerRouteKind.Block);
        Check(policy.Decide(null, "other.example.net").Effective.ProfileId == "fr");
        Check(policy.Decide(null, "example.com").Effective.Kind == ServerRouteKind.Direct);
        Check(policy.Decide(null, "claude.ai.example.org").Effective.ProfileId == "fr");
        Check(claudeRestored.Compile(new[] { "fr" }).Decide(null, "claude.ai").Effective.Kind == ServerRouteKind.Block);
        claudeRestored.SecondaryPaused = true;
        Check(claudeRestored.Compile(available).Decide(null, "api.anthropic.com").Effective.ProfileId == "fr");
        Check(claudeRestored.ClaudeViaSecondary);
        claudeRestored.SecondaryPaused = false;
        typeof(MultiServerSettings).GetMethod("SetSlot", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Invoke(claudeRestored, new object[] { 2, "jp" });
        Check(claudeRestored.Compile(available).Decide(null, "api.anthropic.com").Effective.ProfileId == "jp");
        claudeRestored.ClaudeViaSecondary = false;
        Check(claudeRestored.Compile(available).Decide(null, "api.anthropic.com").Effective.Kind == ServerRouteKind.Direct);
        claudeRestored.ClaudeViaSecondary = true;
        typeof(MultiServerSettings).GetMethod("SetSlot", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Invoke(claudeRestored, new object[] { 2, null });
        Check(!claudeRestored.ClaudeViaSecondary && claudeRestored.Compile(available).Decide(null, "api.anthropic.com").Effective.Kind == ServerRouteKind.Direct);
        var invalid=clone.MultiServer.Copy();invalid.Schema=9;Check(Refuses(()=>Roundtrip(invalid)));
        invalid=clone.MultiServer.Copy();invalid.Rules[0].Target="1";Check(Refuses(()=>invalid.Validate()));
        invalid=clone.MultiServer.Copy();invalid.Rules.Add(invalid.Rules[0].Copy());Check(Roundtrip(invalid).Rules.Count == 3 && invalid.Compile(new[]{"fr","us"}).Decide(@"C:\Apps\ChatGPT.exe", null).Effective.ProfileId == "us");
        invalid=clone.MultiServer.Copy();invalid.RequiresRebinding=true;Check(Refuses(()=>Roundtrip(invalid).Compile(new[]{"fr","us"})));
        var fixture=Path.Combine(args[0],"settings-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(fixture);
        foreach (var style in new[]{ThemePalette.Windows,ThemePalette.MaterialYou,ThemePalette.OneUi,ThemePalette.IosLiquidGlass,ThemePalette.AmberGlass})
        foreach (bool dark in new[]{false,true}) {
            var v=new VisualPreferences{ThemeName=style,DarkMode=dark,DesignSchemaVersion=1,
                AccentHex="#2468AB",MaterialHue=196,TextScale=1.25,ReduceMotion=true};
            v.StoreActiveThemeSettings();
            var restoredVisual=Roundtrip(Roundtrip(v));
            Check(restoredVisual.ThemeName==style && restoredVisual.DarkMode==dark && restoredVisual.DesignSchemaVersion==2);
            Check(restoredVisual.ThemeOverrides.ContainsKey(style) && restoredVisual.MaterialHue==196 && restoredVisual.TextScale==1.25);
            var cloned=FullTransfer.Copy(new AppState{Visual=restoredVisual});
            StateStore.NormalizeForSerialization(cloned);
            Check(cloned.Visual.ThemeName==style && cloned.Visual.AccentHex=="#2468AB" && cloned.Visual.ReduceMotion && cloned.Visual.DarkMode==dark);
        }
        var legacy=Roundtrip(new VisualPreferences{ThemeName=ThemePalette.WindowsDark});
        Check(legacy.DarkMode && legacy.ThemeName==ThemePalette.Windows);
        legacy.DarkMode=false;legacy.ThemeName="Pixel";StateStore.NormalizeForSerialization(new AppState{Visual=legacy});
        Check(!legacy.DarkMode && legacy.ThemeName==ThemePalette.MaterialYou);
        var state=new AppState {Routing=clone,Visual=legacy};state.Visual.MaterialHue=188;
        var full=Path.Combine(fixture,"full.json");PortableConfigService.Export(state,full);
        Check(PortableConfigService.Import(full).Routing.MultiServer.Rules[0].ProfileId=="us");
        var portable=Path.Combine(fixture,"settings.json");PortableConfigService.ExportSettingsOnly(state,portable);
        var imported=PortableConfigService.ImportSettingsOnly(portable);
        Check(imported.Routing.MultiServer.RequiresRebinding);
        Check(imported.Routing.MultiServer.Rules[0].ProfileId=="us");
        Check(!state.Routing.MultiServer.RequiresRebinding);
        Check(Refuses(()=>imported.Routing.MultiServer.Compile(new[]{"fr","us"})));
        imported.Routing.MultiServer.RequiresRebinding=false;
        var target=new AppState();PortableConfigService.ApplySettingsOnly(target,imported);
        Check(target.Visual.ThemeName==ThemePalette.MaterialYou && !target.Visual.DarkMode && target.Visual.MaterialHue==188);
        Check(PortableConfigService.Import(full).Visual.ThemeName==ThemePalette.MaterialYou);
        Check(target.Routing.MultiServer.RequiresRebinding);
        Check(!imported.Routing.MultiServer.RequiresRebinding);
        Check(Refuses(()=>ConfigBuilder.Build(new VpnProfile(),clone)));
        Check(Refuses(()=>RealityConfigBuilder.Build(new VpnProfile(),clone)));
        Console.WriteLine("PASS "+count+" actual Windows persistence/portable/clone assertions");
    }
}