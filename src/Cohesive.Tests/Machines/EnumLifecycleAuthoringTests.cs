using System.Text.Json.Serialization;
using Cohesive.Machines;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Machines;

namespace Cohesive.Tests.Machines;

public sealed class EnumLifecycleAuthoringTests
{
    [JsonConverter(typeof(JsonStringEnumConverter<Phase>))]
    public enum Phase { Draft, [JsonStringEnumMemberName("ready-to-ship")] Packed }
    public enum Aliased { A, B = A }
    [DomainEntity(typeof(Module), "test/order")]
    public sealed record Order(Phase Status);

    [Fact]
    public void Shorthand_preserves_machine_shape_and_exact_action_transition_reference()
    {
        var author = Machine.Define("order", "1");
        var states = author.EnumStates(Phase.Draft);
        var pack = author.Action("pack");
        pack.Edge().From(states[Phase.Draft]).To(states[Phase.Packed]);
        pack.Edge("repeat").From(states[Phase.Packed]).To(states[Phase.Packed]);
        var source = Machine.Define("order", "1");
        var draft = source.State("Draft").Initial();
        var packed = source.State("Packed");
        var explicitPack = source.Action("pack");
        explicitPack.Edge().From(draft).To(packed);
        explicitPack.Edge("repeat").From(packed).To(packed);
        Assert.Equal(source.Build().Document.Reference, author.Build().Document.Reference);
        var explicitBinding = new MachineDiscriminatorBinding<Order, Phase>(source.Build(), o => o.Status)
            .Map(draft, Phase.Draft).Map(packed, Phase.Packed);
        var binding = states.Bind((Order o) => o.Status);
        var template = ObjectEntityDefinition.For<Order>(new("order"));
        Assert.Equal(explicitBinding.Bind(template).StateShape.QualifiedId, binding.Bind(template).StateShape.QualifiedId);
        var bound = new DomainModelBuilder().Discover(DomainDiscovery.For<Module>().WithMachine(binding)).Entity<Order>();
        var baseline = bound.Transition<bool>(new("test/order/pack"), new("3"), t => t.Move(explicitPack, (_, _) => false).Return(true));
        var shorter = bound.OnAction(pack, (_, _) => false, true, new("3"));
        Assert.Equal(baseline.Reference, shorter.Reference);
        Assert.True(shorter.Compile().IsSuccessful);
        Assert.Equal("elsewhere", bound.OnAction(pack, (_, _) => false, true, new("8"), new("elsewhere")).Reference.DefinitionId.Value);
    }

    sealed class Module { }

    [Fact]
    public void Undefined_alias_and_unmapped_states_are_setup_errors()
    {
        var machine = Machine.Define("order", "1");
        Assert.Throws<ArgumentException>(() => machine.EnumStates(Aliased.A));
        Assert.Throws<ArgumentException>(() => machine.EnumStates((Phase)999));
        var states = machine.EnumStates(Phase.Draft);
        Assert.Throws<ArgumentOutOfRangeException>(() => states[(Phase)999]);
        var other = machine.State("other").Final();
        machine.Edge("pack").From(states[Phase.Draft]).To(states[Phase.Packed]);
        machine.Edge("other").From(states[Phase.Packed]).To(other);
        Assert.Throws<ArgumentException>(() => states.Bind((Order o) => o.Status));
    }
}
