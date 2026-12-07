NEventStore.Persistence.Mongo
===

Mongo Persistence Engine for NEventStore

NEventStore.Persistence.MongoDB currently supports:

- .net6.0+
- .net standard 2.1
- .net framework 4.7.2

MongoDB server requirement
===

MongoDB **4.2 or later** is required. Snapshot metadata updates use aggregation update
pipelines introduced in 4.2. This is a breaking server requirement: upgrade MongoDB
before upgrading this adapter. Version 4.2 is the minimum feature level, not a
recommended production release; use a supported MongoDB release.

No stored-schema migration is required. The fix preserves configured write concerns
and prevents new snapshot counter races; it does not repair previously incorrect
counters or provide transactional snapshot/commit or stream-lifecycle guarantees.
For legacy missing/null counters, the head-minus-snapshot fallback cannot reconstruct
commit increments that have not yet reached the head.

Build Status
===

Branches:

- master [![CI](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/actions/workflows/ci.yml)
- develop [![CI](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/actions/workflows/ci.yml/badge.svg?branch=develop)](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/actions/workflows/ci.yml)


Information
===

ChangeLog can be found [here](Changelog.md)

## Install the consumer skill

Run the command from your application project. It installs agent instructions.
Install the `NEventStore.Persistence.MongoDB` library separately through NuGet.
Select `neventstore-persistence-mongodb` for application setup, safe polling, and
upgrades.

**Latest stable.** Use `master`, the stable release branch, once 14.0.0 has been
merged there with the skill.

```sh
npx skills add "NEventStore/NEventStore.Persistence.MongoDB#master" --skill "neventstore-persistence-mongodb"
```

**Pin to library 14.0.0.** Use this command after the `14.0.0` tag containing
the skill is published.

```sh
npx skills add "NEventStore/NEventStore.Persistence.MongoDB#14.0.0" --skill "neventstore-persistence-mongodb"
```

## How to Build (locally)

- clone the repository with:

```
git clone --recursive https://github.com/NEventStore/NEventStore.Persistence.MongoDB.git
```

or

```
git clone https://github.com/NEventStore/NEventStore.Persistence.MongoDB.git
git submodule update
```

To build the project locally on a Windows Machine:

- Optional: update `.\src\.nuget\NEventStore.Persistence.MongoDB.nuspec` file if needed (before creating relase packages).
- Open a Powershell console in Administrative mode and run the build script `build.ps1` in the root of the repository.

## How to Run Unit Tests (locally)

- Install Database engines or use Docker to run them in a container (you can use the scripts in `./docker` folder).
- Define the following environment variables:

  ```
  NEventStore.MongoDB="mongodb://localhost:50002/NEventStore"
  ```

For replica-set coverage, including election and rollback tests, see the
[local Docker replica-set setup](docker/Readme.md#replica-set-tests).

### MongoDB driver coverage

The production reference stays at MongoDB.Driver 3.0.0 and the published range stays
`[3.0.0,4.0.0)`. Only the test project accepts `MongoDbDriverTestVersion`; its default
is the pinned current stable 3.x release, 3.14.1. CI runs the same full suite for
3.0.0 and 3.14.1 on net8.0, net9.0 and net10.0 in separate jobs with MongoDB 7.0.45. One additional net10.0/3.14.1 job retains
MongoDB 9.0.4 coverage without pairing that server with the baseline driver.
MongoDB 7 also avoids the [MongoDB 8/Linux 6.19 startup incompatibility](https://jira.mongodb.org/browse/SERVER-121912).
.NET Framework 4.7.2 is compiled but not executed. This matrix does not establish
compatibility with every MongoDB server or every intervening driver release.

Run either lane locally (do not reuse `--no-restore` or `--no-build` outputs when
switching versions):

```powershell
dotnet test ./src/NEventStore.Persistence.MongoDB.Tests/NEventStore.Persistence.MongoDB.Core.Tests.csproj -c Release -f net8.0 -p:MongoDbDriverTestVersion=3.0.0
dotnet test ./src/NEventStore.Persistence.MongoDB.Tests/NEventStore.Persistence.MongoDB.Core.Tests.csproj -c Release -f net8.0 -p:MongoDbDriverTestVersion=3.14.1
```

When a new stable 3.x driver is released, update the test-project default and the
CI current-lane/verification pins together, then review both lanes' results. Keep
the baseline and production package contract unchanged. Do not use floating versions.
CI checks the resolved Driver and BSON packages for every target and verifies the
packed package's dependency ranges and consumer restore without publishing it.

## Run Benchmarks (locally)

- Build benchmark project:

```powershell
dotnet build .\src\NEventStore.Persistence.MongoDB.Benchmark\NEventStore.Persistence.MongoDB.Benchmark.csproj -c Release
```

- Set benchmark connection string in current shell:

```powershell
$env:NEventStore.MongoDB = 'mongodb://localhost:50002/NEventStore'
```

- List all discovered benchmark cases:

```powershell
dotnet .\src\NEventStore.Persistence.MongoDB.Benchmark\bin\Release\net8.0\NEventStore.Persistence.MongoDB.Benchmark.dll --list flat
```

- Run all benchmark cases:

```powershell
dotnet .\src\NEventStore.Persistence.MongoDB.Benchmark\bin\Release\net8.0\NEventStore.Persistence.MongoDB.Benchmark.dll --filter *
```

- Run specific benchmark class or method via filter:

```powershell
dotnet .\src\NEventStore.Persistence.MongoDB.Benchmark\bin\Release\net8.0\NEventStore.Persistence.MongoDB.Benchmark.dll --filter *CheckpointGeneratorBenchmarks*
dotnet .\src\NEventStore.Persistence.MongoDB.Benchmark\bin\Release\net8.0\NEventStore.Persistence.MongoDB.Benchmark.dll --filter *ReadFromEventStoreAsyncBenchmarks.ReadFromEventStoreAsync*
```

## Run Tests in Visual Studio

To run tests in visual studio using NUnit as a Test Runner you need to explicitly exclude "Explicit Tests" from running adding the following filter in the test explorer section:

```
-Trait:"Explicit"
```

## GUID

Pay attention to GUID serialization and deserialization, MongoDB driver uses a specific representation for GUIDs.

Up to MongoDb 2.30.0 the driver uses the `CSharpLegacy` representation for GUIDs (drivers for other languages use a different byte ordering).

From 3.0.0 the driver default to the `Standard` representation (which has the same byte ordering in all the different drivers).

The `CommitId` of each `CommitAttempt` is actually a GUID, to guarantee compatibility for old projects you should to use the `CSharpLegacy` representation,
you can do this either by:

- Configuring a GUID Serializer globally for the MongoDB driver:
  ```csharp
  BsonSerializer.RegisterSerializer(new GuidSerializer(GuidRepresentation.CSharpLegacy));
  ```

- Customizing the serialization for the `CommitId` property of the `MongoCommit` class (see below):
  ```csharp
  BsonClassMap.RegisterClassMap<MongoCommit>(cm =>
  {
    cm.AutoMap();
    cm.GetMemberMap(c => c.CommitId).SetSerializer(new GuidSerializer(GuidRepresentation.CSharpLegacy));
  });
  ```

To serialize GUIDs in Lists or Dictionary of objects, you should also remember to properly set the Guid representation for the object serializer, with something like:
```csharp
BsonSerializer.RegisterSerializer(new ObjectSerializer(
  BsonSerializer.LookupDiscriminatorConvention(typeof(object)), GuidRepresentation.CSharpLegacy, ObjectSerializer.AllAllowedTypes));

```

Reference: 
- [GUIDs](https://www.mongodb.com/docs/drivers/csharp/current/fundamentals/serialization/guid-serialization/)
- [Guid Representation in Dictionary](https://jira.mongodb.org/browse/CSHARP-4987?jql=text%20~%20%22GuidRepresentation%20dictionary%22)


## Configure / Customize Commit Serialization

You can configure the serialization process using the standard methods offered by the MongoDB C# driver.

You'll need to specify the class mapping or implement an `IBsonSerializationProvider` for the `MongoCommit` class and register it before you start using any database operation.

For detailed information on how to configure the serialization in MongoDB head to the official [Serialization](https://www.mongodb.com/docs/drivers/csharp/current/fundamentals/serialization/) page.

### BsonClassMap

```csharp
public static void MapMongoCommit()
{
  if (!BsonClassMap.IsClassMapRegistered(typeof(MongoCommit)))
  {
    BsonClassMap.RegisterClassMap<MongoCommit>(cm =>
    {
      cm.AutoMap();
      // change how the Headers collection is serialized
      cm.MapMember(c => c.Headers)
        .SetSerializer(
          new ImpliedImplementationInterfaceSerializer<IDictionary<string, object>, Dictionary<string, object>>()
            .WithImplementationSerializer(
              new DictionaryInterfaceImplementerSerializer<Dictionary<string, object>>(global::MongoDB.Bson.Serialization.Options.DictionaryRepresentation.Document)
            ));
      // your custom mapping goes here
    });
  }
}
```

### IBsonSerializationProvider

```csharp
class MongoCommitProvider : IBsonSerializationProvider
{
    public IBsonSerializer GetSerializer(Type type)
    {
        if (type == typeof(MongoCommit))
        {
            return new MongoCommitSerializer();
        }
        return null;
    }
}

class MongoCommitSerializer : SerializerBase<MongoCommit>
{
    public override MongoCommit Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        // read the BsonDocument manually and return an instance of the MongoCommit class
    }

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, int value)
    {
        // write the BsonDocument manually serializing each property of the MongoCommit class
    }
}
```

You can then register the serialization provider using: [```BsonSerializer.RegisterSerializationProvider```](http://api.mongodb.com/csharp/2.2/html/M_MongoDB_Bson_Serialization_BsonSerializer_RegisterSerializationProvider.htm)

## How to contribute

### Git-Flow

This repository uses GitFlow to develop, if you are not familiar with GitFlow you can look at the following link.

* [A Successful Git Branching Model](http://nvie.com/posts/a-successful-git-branching-model/)
* [Git Flow Cheat-Sheet](http://danielkummer.github.io/git-flow-cheatsheet/)
* [Git Flow for GitHub](https://datasift.github.io/gitflow/GitFlowForGitHub.html)

### Installing and configuring Git Flow

Probably the most straightforward way to install GitFlow on your machine is installing [Git Command Line](https://git-for-windows.github.io/), then install the [Visual Studio Plugin for Git-Flow](https://visualstudiogallery.msdn.microsoft.com/27f6d087-9b6f-46b0-b236-d72907b54683). This plugin is accessible from the **Team Explorer** menu and allows you to install GitFlow extension directly from Visual Studio with a simple click. The installer installs standard GitFlow extension both for command line and for Visual Studio Plugin.

Once installed you can use GitFlow right from Visual Studio or from Command line, which one you prefer.

### Build machine and GitVersion

Build machine uses [GitVersion](https://github.com/GitTools/GitVersion) to manage automatic versioning of assemblies and Nuget Packages. You need to be aware that there are a rule that does not allow you to directly commit on master, or the build will fail. 

A commit on master can be done only following the [Git-Flow](http://nvie.com/posts/a-successful-git-branching-model/) model, as a result of a new release coming from develop, or with an hotfix. 

### Quick Info for NEventStore projects

Just clone the repository and from command line checkout develop branch with 

```
git checkout develop
```

Then from command line run GitFlow initialization scripts

```
git flow init
```

You can leave all values as default. Now your repository is GitFlow enabled.

### Note on Nuget version on Nuspec

Remember to update `.\src\.nuget\NEventStore.Persistence.MongoDB.nuspec` file if needed (before creating relase packages).

The .nuspec file is needed because the new `dotnet pack` command has problems dealing with ProjectReferences, submodules get the wrong version number.

While we are on develop branch, (suppose we just bumped major number so the driver version number is 6.0.0-unstablexxxx), we need to declare that this persistence driver depends from a version greater than the latest published. If the latest version of NEventStore 5.x.x wave iw 5.4.0 we need to declare this package dependency as

(5.4, 7)

This means, that we need a NEventStore greater than the latest published, but lesser than the next main version. This allows version 6.0.0-unstable of NEventStore to satisfy the dependency. We remember that prerelease package are considered minor than the stable package. Es.

5.4.0
5.4.1
6.0.0-unstable00001
6.0.0