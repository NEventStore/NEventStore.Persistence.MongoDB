# Set up the MongoDB adapter

Install the adapter in the application project.

```sh
dotnet add package NEventStore.Persistence.MongoDB --version 14.0.0
```

The adapter package targets `net472`, `netstandard2.1`, `net6.0`, `net8.0`, `net9.0`, and `net10.0`. It depends on `NEventStore` `[10.3.0,11.0.0)` and `MongoDB.Driver` `[3.0.0,4.0.0)`. MongoDB 4.2 is the adapter's minimum server feature level. Use a supported server release compatible with your resolved MongoDB driver. Storage initialization needs permission to create indexes.

Set `EVENT_STORE_MONGODB` to a MongoDB URI with a database name. This example writes one event. Use the `Func<string>` overload of `UsingMongoPersistence` to pass a URI on any target framework. On .NET Framework the string overload takes a configuration connection-string name.

```csharp
using System;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using NEventStore;
using NEventStore.Serialization;

var connectionString = Environment.GetEnvironmentVariable("EVENT_STORE_MONGODB")
    ?? throw new InvalidOperationException("Set EVENT_STORE_MONGODB first.");

// For a new application and database, register once at startup before BSON use.
BsonSerializer.RegisterSerializer(new GuidSerializer(GuidRepresentation.Standard));

using var store = Wireup.Init()
    .UsingMongoPersistence(() => connectionString, new DocumentObjectSerializer())
    .InitializeStorageEngine()
    .Build();

const string bucketId = "orders";
var streamId = Guid.NewGuid().ToString("N");
using var stream = store.CreateStream(bucketId, streamId);
stream.Add(new EventMessage { Body = "Order placed" });
stream.CommitChanges(Guid.NewGuid());
```

For an existing database, retain its GUID representation and serializer configuration. Changing from `CSharpLegacy` to `Standard` requires migrating the stored GUIDs. `DocumentObjectSerializer` passes objects to the BSON driver. Keep your established serializer and BSON mappings when upgrading an existing store.
