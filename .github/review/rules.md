# Code Style Rules

## No Comments

- Code must not contain comments. Names of classes, methods and variables must explain intent.
- If you touch a class that contains comments, remove all comments in that class.
- XML doc comments (`///`) count as comments and are removed too.

## Single Responsibility

- Each class has exactly one responsibility and one reason to change.
- If a class starts to do several things (e.g. validation + persistence + mapping), split it into separate classes and inject them.
- When modifying an existing class, check that the change does not add a second responsibility. If it does, extract it into a new class.

## Method Parameters

- A method must have at most 3 parameters.
- If more parameters are needed, pack them into a dedicated type (`readonly record struct` or `record`) and pass it instead.

Bad:

```csharp
public Task<Result> CreateProject(string title, string description, string url, IReadOnlyList<string> tags, CancellationToken cancellationToken)
```

Good:

```csharp
public readonly record struct CreateProjectRequest(string Title, string Description, string Url, IReadOnlyList<string> Tags);

public Task<Result> CreateProject(CreateProjectRequest request, CancellationToken cancellationToken)
```

## Constructors

- A class with up to 3 constructor parameters may use a primary constructor.
- A class with more than 3 constructor parameters must use an explicit constructor that assigns `private readonly` fields.

Bad:

```csharp
public sealed class ProjectService(IProjectRepository repository, ITagRepository tagRepository, IFileStorage fileStorage, ILogger<ProjectService> logger)
```

Good:

```csharp
public sealed class ProjectService
{
    private readonly IProjectRepository _repository;
    private readonly ITagRepository _tagRepository;
    private readonly IFileStorage _fileStorage;
    private readonly ILogger<ProjectService> _logger;

    public ProjectService(
    IProjectRepository repository,
    ITagRepository tagRepository,
    IFileStorage fileStorage,
    ILogger<ProjectService> logger)
    {
        _repository = repository;
        _tagRepository = tagRepository;
        _fileStorage = fileStorage;
        _logger = logger;
    }
}
```

## Loops

- Use `for` instead of `foreach` wherever the collection is indexable (arrays, `List<T>`, `IReadOnlyList<T>`, `IList<T>`, `string`, `Span<T>`).
- `foreach` is allowed only when indexing is impossible (`IEnumerable<T>`, `Dictionary`, `HashSet`, LINQ results, async streams).

Bad:

```csharp
foreach (var project in projects)
{
    Publish(project);
}
```

Good:

```csharp
for (var i = 0; i < projects.Count; i++)
{
    var project = projects[i];
    Publish(project);
}
```

## Logging

- Use string interpolation in log messages instead of message templates with placeholders.

Bad:

```csharp
_logger.LogDebug("Create repository: {RepositoryName}", entity.Name);
```

Good:

```csharp
_logger.LogDebug($"Create repository: {entity.Name}");
```

## Arguments Are Prepared Before the Call

- Do not create objects or call other methods inline inside an argument list of a method or constructor call.
- First assign the value to a local variable with a meaningful name, then pass the variable.

Bad:

```csharp
Test(new TestContext());
Save(mapper.Map(project), GetCurrentUser());
```

Good:

```csharp
var testContext = new TestContext();
Test(testContext);

var projectEntity = mapper.Map(project);
var currentUser = GetCurrentUser();
Save(projectEntity, currentUser);
```
