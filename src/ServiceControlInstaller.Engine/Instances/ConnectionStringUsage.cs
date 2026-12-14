namespace ServiceControlInstaller.Engine.Instances
{
    using System.Text.Json.Serialization;

    [JsonConverter(typeof(JsonStringEnumConverter<ConnectionStringUsage>))]
    public enum ConnectionStringUsage
    {
        Required,
        Optional,
        None
    }
}
