using Yape.Host.Ai;

namespace Yape.Host.Tests;

public class ModelStoreTests
{
    static readonly ModelInfo Model = ModelStore.All[0];

    [Fact]
    public void A_test_instance_reads_a_model_only_the_default_folder_has()
    {
        using var dir = new TempDir();
        var own = Directory.CreateDirectory(dir.File("instance/models")).FullName;
        var shared = Directory.CreateDirectory(dir.File("default/models")).FullName;
        File.WriteAllText(Path.Combine(shared, Model.File), "shared");

        Assert.Equal(Path.Combine(shared, Model.File), ModelStore.Locate(Model, own, shared));
    }

    [Fact]
    public void The_instance_folder_takes_precedence_over_the_default()
    {
        using var dir = new TempDir();
        var own = Directory.CreateDirectory(dir.File("instance/models")).FullName;
        var shared = Directory.CreateDirectory(dir.File("default/models")).FullName;
        File.WriteAllText(Path.Combine(own, Model.File), "own");
        File.WriteAllText(Path.Combine(shared, Model.File), "shared");

        Assert.Equal(Path.Combine(own, Model.File), ModelStore.Locate(Model, own, shared));
    }

    [Fact]
    public void A_model_neither_folder_has_is_looked_for_in_the_instance_folder()
    {
        using var dir = new TempDir();
        var own = dir.File("instance/models");
        var shared = dir.File("default/models");

        Assert.Equal(Path.Combine(own, Model.File), ModelStore.Locate(Model, own, shared));
        Assert.Equal(Path.Combine(own, Model.File), ModelStore.Locate(Model, own, null));
    }
}
