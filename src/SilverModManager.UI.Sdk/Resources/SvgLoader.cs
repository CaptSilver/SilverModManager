using System.Xml;
using Avalonia.Media;
using Avalonia.Svg.Skia;
using SilverModManager.Sdk.Resources;

namespace SilverModManager.UI.Sdk.Resources;

public sealed class SvgLoader<TResourceIdentifier, TInnerType> : ANestedResourceLoader<TResourceIdentifier, IImage, byte[]>
    where TResourceIdentifier : notnull
    where TInnerType : IImage
{
    public delegate IResourceLoader<TResourceIdentifier, TInnerType> Factory(IResourceLoader<TResourceIdentifier, byte[]> inner);

    private static readonly XmlReaderSettings SvgXmlReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    private readonly IResourceLoader<TResourceIdentifier, TInnerType> _next;
    private readonly AsyncLocal<Resource<byte[]>?> _currentResource = new();

    public SvgLoader(
        Factory factory,
        IResourceLoader<TResourceIdentifier, byte[]> innerLoader
    ) : base(innerLoader)
    {
        var loader = ResourceLoader.Create<TResourceIdentifier, byte[], AsyncLocal<Resource<byte[]>?>>(
            _currentResource,
            static (currentResource, resourceIdentifier, _) =>
            {
                var resource = currentResource.Value
                    ?? throw new InvalidOperationException($"No buffered resource is available for '{resourceIdentifier}'.");
                return ValueTask.FromResult(resource);
            });

        _next = factory.Invoke(loader);
    }

    protected override async ValueTask<Resource<IImage>> ProcessResourceAsync(
        Resource<byte[]> resource,
        TResourceIdentifier resourceIdentifier,
        CancellationToken cancellationToken)
    {
        if (IsSvg(resource.Data))
        {
            using var stream = new MemoryStream(resource.Data, writable: false);
            var source = SvgSource.LoadFromStream(stream);
            var svgImage = new SvgImage
            {
                Source = source,
            };

            return resource.WithData<IImage>(svgImage);
        }

        var previous = _currentResource.Value;
        _currentResource.Value = resource;

        try
        {
            var res = await _next.LoadResourceAsync(resourceIdentifier, cancellationToken);
            return res.Cast<TInnerType, IImage>();
        }
        finally
        {
            _currentResource.Value = previous;
        }
    }

    private static bool IsSvg(byte[] data)
    {
        var offset = 0;
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            offset = 3;

        while (offset < data.Length && data[offset] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            offset++;

        if (offset >= data.Length || data[offset] != (byte)'<')
            return false;

        using var stream = new MemoryStream(data, writable: false);
        try
        {
            using var xmlReader = XmlReader.Create(stream, SvgXmlReaderSettings);
            return xmlReader.MoveToContent() == XmlNodeType.Element
                && "svg".Equals(xmlReader.Name, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}

public static partial class Extensions
{
    public static IResourceLoader<TResourceIdentifier, IImage> EnableSvgSupport<TResourceIdentifier, TInnerType>(
        this IResourceLoader<TResourceIdentifier, byte[]> inner,
        SvgLoader<TResourceIdentifier, TInnerType>.Factory factory)
        where TResourceIdentifier : notnull
        where TInnerType : IImage
    {
        return inner.Then(
            state: factory,
            factory: static (factory, inner) => new SvgLoader<TResourceIdentifier,TInnerType>(
                factory: factory,
                innerLoader: inner
            )
        );
    }
}
