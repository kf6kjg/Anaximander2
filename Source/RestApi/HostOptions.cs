using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace RestApi {
	public sealed class HostOptions {
		public string Domain { get; init; } = "localhost";
		public string ListenAddress { get; init; }
		public int Port { get; init; } = 6473;
		public bool UseSsl { get; init; }
		public string CertificatePath { get; init; }
		public string CertificatePassword { get; init; }
		public Uri AdvertisedBaseUri { get; init; }
		public IReadOnlyList<string> ApiKeys { get; init; } = Array.Empty<string>();
		public int UpdateQueueCapacity { get; init; } = 32;
		public long MaxRequestBodyBytes { get; init; } = 16384;
	}

	public sealed class Handlers {
		public Func<Guid, CancellationToken, Task<RulesModel>> GetMapRules { get; init; }
		public Func<Guid, ChangeInfo, CancellationToken, Task> UpdateRegion { get; init; }
	}
}
