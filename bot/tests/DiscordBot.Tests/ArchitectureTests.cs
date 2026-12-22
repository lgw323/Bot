using System.Reflection;

namespace DiscordBot.Tests;

public sealed class ArchitectureTests
{
    [Fact]
    public void DomainContractsDoNotDependOnDiscordOrTrialAdapters()
    {
        const BindingFlags C_All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        Type[] domain = [typeof(MusicPlayer), typeof(MusicMix), typeof(Voice), typeof(Community), typeof(MusicShelf),
            typeof(MusicState), typeof(Database), typeof(CodexState), typeof(Track), typeof(Library), typeof(Suggest)];
        static void Check(Type _type)
        {
            Assert.False(_type.Assembly.GetName().Name?.StartsWith("Discord.Net", StringComparison.Ordinal));
            Assert.DoesNotContain(_type, new[] { typeof(Lab), typeof(TestServer), typeof(Inspection), typeof(BotOnly), typeof(MusicTrial) });
            if (_type.GetElementType() is { } item) { Check(item); }
            foreach (var argument in _type.GenericTypeArguments) { Check(argument); }
        }
        foreach (var type in domain)
        {
            foreach (var field in type.GetFields(C_All)) { Check(field.FieldType); }
            foreach (var method in type.GetMethods(C_All).Cast<MethodBase>().Concat(type.GetConstructors(C_All)))
            {
                if (method is MethodInfo info) { Check(info.ReturnType); }
                foreach (var argument in method.GetParameters()) { Check(argument.ParameterType); }
            }
        }
        Assert.DoesNotContain(typeof(Program).Assembly.GetReferencedAssemblies(),
            _reference => _reference.Name is "DiscordBot.Tests" || _reference.Name!.StartsWith("xunit", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task InteractionFailuresAreReportedAndFreeCapacityAsync()
    {
        int reported = 0;
        var tasks = new InteractionTasks(_ => Interlocked.Increment(ref reported));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        for (int i = 1; i <= 32; i++)
        {
            Assert.True(tasks.Submit(() => throw new IOException()));
            while (Volatile.Read(ref reported) != i) { await Task.Delay(1, limit.Token); }
        }
        Assert.True(tasks.Submit(() => Task.CompletedTask));
        await tasks.DrainAsync();
        Assert.Equal(32, reported);
        Assert.False(tasks.Submit(() => Task.CompletedTask));
    }
}
