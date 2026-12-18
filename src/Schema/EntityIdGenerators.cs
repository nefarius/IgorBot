using MongoDB.Bson.Serialization;
using MongoDB.Entities;

namespace IgorBot.Schema;

/// <summary>
///     Hooks the composite string IDs into MongoDB.Entities 26, which generates IDs through
///     <see cref="IIdGenerator" /> instead of <c>IEntity.GenerateNewID()</c>.
/// </summary>
internal static class EntityIdGenerators
{
    public static void Register()
    {
        DB.RegisterIdGenerator<GuildMember>(new CompositeIdGenerator<GuildMember>(member => member.GenerateNewID()));
        DB.RegisterIdGenerator<GuildConfigEntity>(
            new CompositeIdGenerator<GuildConfigEntity>(entity => entity.GenerateNewID()));
        DB.RegisterIdGenerator<GuildProperties>(
            new CompositeIdGenerator<GuildProperties>(entity => entity.GenerateNewID()));
        DB.RegisterIdGenerator<NewbieChannel>(
            new CompositeIdGenerator<NewbieChannel>(channel => channel.GenerateNewID()));
        DB.RegisterIdGenerator<StrangerApplicationEmbed>(
            new CompositeIdGenerator<StrangerApplicationEmbed>(embed => embed.GenerateNewID()));
        DB.RegisterIdGenerator<HoneypotReconciliationState>(
            new CompositeIdGenerator<HoneypotReconciliationState>(state => state.GenerateNewID()));
        DB.RegisterIdGenerator<StatusPanelReconciliationState>(
            new CompositeIdGenerator<StatusPanelReconciliationState>(state => state.GenerateNewID()));
    }

    private sealed class CompositeIdGenerator<T>(Func<T, string> generate) : IIdGenerator
        where T : IEntity
    {
        public object GenerateId(object container, object document) => generate((T)document);

        public bool IsEmpty(object id) => string.IsNullOrEmpty(id as string);
    }
}
