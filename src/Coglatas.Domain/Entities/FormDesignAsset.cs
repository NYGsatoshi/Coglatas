namespace Coglatas.Domain.Entities;

public enum FormDesignImagePlacement { Start, Center, End }

public sealed record FormDesignCrop
{
    public FormDesignCrop(decimal left, decimal top, decimal width, decimal height)
    {
        if (left < 0 || top < 0 || left >= 1 || top >= 1 ||
            width <= 0 || height <= 0 || width > 1 - left || height > 1 - top)
        {
            throw new ArgumentException("A form design crop must stay within the image.");
        }

        Left = left;
        Top = top;
        Width = width;
        Height = height;
    }

    public decimal Left { get; }
    public decimal Top { get; }
    public decimal Width { get; }
    public decimal Height { get; }
}

/// <summary>An internal reference to one exact FileObject content version.</summary>
public sealed record FormDesignAsset
{
    public FormDesignAsset(Guid fileObjectId, string contentSha256, bool isDecorative, string? alternativeText,
        FormDesignCrop? crop = null, FormDesignImagePlacement placement = FormDesignImagePlacement.Center)
    {
        if (fileObjectId == Guid.Empty)
        {
            throw new ArgumentException("A form design asset requires a file object.", nameof(fileObjectId));
        }

        if (contentSha256 is not { Length: 64 } || !contentSha256.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("A form design asset requires a SHA-256 content identity.", nameof(contentSha256));
        }

        var text = alternativeText?.Trim() ?? string.Empty;
        if (isDecorative ? text.Length != 0 : text.Length is 0 or > 500)
        {
            throw new ArgumentException(isDecorative
                ? "A decorative image must have empty alternative text."
                : "A meaningful image needs alternative text of up to 500 characters.",
                nameof(alternativeText));
        }

        if (!Enum.IsDefined(placement))
        {
            throw new ArgumentOutOfRangeException(nameof(placement));
        }

        FileObjectId = fileObjectId;
        ContentSha256 = contentSha256.ToLowerInvariant();
        IsDecorative = isDecorative;
        AlternativeText = text;
        Crop = crop;
        Placement = placement;
    }

    public Guid FileObjectId { get; }
    public string ContentSha256 { get; }
    public bool IsDecorative { get; }
    public string AlternativeText { get; }
    public FormDesignCrop? Crop { get; }
    public FormDesignImagePlacement Placement { get; }
}
