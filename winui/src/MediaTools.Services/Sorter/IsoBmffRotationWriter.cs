#nullable enable
using System;
using System.IO;
using MediaTools.Modules.Sorter;

namespace MediaTools.Modules.Sorter;

internal sealed record IsoBmffRotationEdit(
    long MatrixOffset,
    int OriginalRotation,
    int TargetRotation,
    byte[] OriginalMatrix,
    byte[] TargetMatrix);

/// <summary>
/// ISO BMFF 旋转矩阵编辑的宿主接缝：矩阵定位、构造、摘要与事务式改写均在 Rust
/// <c>orient.rotation.*</c> 中完成，本类只保留公开记录与调用边界。
/// </summary>
internal static class IsoBmffRotationWriter
{
    private const int MatrixLength = 36;

    private sealed record NativeEdit(
        long MatrixOffset,
        int OriginalRotation,
        int TargetRotation,
        byte[] OriginalMatrix,
        byte[] TargetMatrix);

    private sealed record EditResponse(NativeEdit? Edit);
    private sealed record RotationReadResponse(bool Ok, int Rotation);
    private sealed record NativeIdentity(long Length, string Sha256);
    private sealed record IdentitiesResponse(NativeIdentity Before, NativeIdentity After);
    private sealed record OperationResponse(bool Ok);

    private static IsoBmffRotationEdit? Map(NativeEdit? edit)
        => edit is null ? null : new IsoBmffRotationEdit(edit.MatrixOffset, edit.OriginalRotation,
            edit.TargetRotation, edit.OriginalMatrix, edit.TargetMatrix);

    internal static bool TryPrepare(string path, int targetRotation, out IsoBmffRotationEdit? edit)
    {
        edit = null;
        if (targetRotation is not (0 or 90 or 180 or 270) || string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        try
        {
            EditResponse response = OrientNative.Call<EditResponse>("orient.rotation.prepare",
                new { path, targetRotation });
            edit = Map(response.Edit);
            return edit is not null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool TryPrepareExact(string path, byte[] targetMatrix, out IsoBmffRotationEdit? edit)
    {
        edit = null;
        if (targetMatrix is null || targetMatrix.Length != MatrixLength || string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        try
        {
            EditResponse response = OrientNative.Call<EditResponse>("orient.rotation.prepare_exact",
                new { path, targetMatrix });
            edit = Map(response.Edit);
            return edit is not null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool TryReadRotation(string path, out int rotation)
    {
        rotation = 0;
        try
        {
            RotationReadResponse response = OrientNative.Call<RotationReadResponse>("orient.rotation.read", new { path });
            rotation = response.Rotation;
            return response.Ok;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static (SortFileIdentity Before, SortFileIdentity After) ComputeIdentities(string path, IsoBmffRotationEdit edit)
    {
        IdentitiesResponse response = OrientNative.Call<IdentitiesResponse>("orient.rotation.identities", new
        {
            path,
            matrixOffset = edit.MatrixOffset,
            targetMatrix = edit.TargetMatrix
        });
        return (new SortFileIdentity(response.Before.Length, response.Before.Sha256),
            new SortFileIdentity(response.After.Length, response.After.Sha256));
    }

    internal static void Apply(string path, IsoBmffRotationEdit edit)
    {
        OrientNative.Call<OperationResponse>("orient.rotation.apply", new
        {
            path,
            edit = new
            {
                matrixOffset = edit.MatrixOffset,
                originalRotation = edit.OriginalRotation,
                targetRotation = edit.TargetRotation,
                originalMatrix = edit.OriginalMatrix,
                targetMatrix = edit.TargetMatrix
            }
        });
    }
}
