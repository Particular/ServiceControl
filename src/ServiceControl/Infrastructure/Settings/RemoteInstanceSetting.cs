namespace ServiceBus.Management.Infrastructure.Settings
{
    using System;
    using System.Text.Json.Serialization;
    using ServiceControl.Infrastructure.Settings;

    public class RemoteInstanceSetting
    {
        public RemoteInstanceSetting(string baseAddress)
        {
            BaseAddress = (baseAddress ?? throw new ArgumentNullException(nameof(baseAddress))).Replace("/api", string.Empty);
            InstanceId = InstanceIdGenerator.FromApiUrl(BaseAddress);
        }

        [JsonPropertyName("api_uri")] // for legacy reasons this property is serialized as api_uri
        public string BaseAddress { get; }

        [JsonIgnore]
        public string InstanceId { get; }
    }
}