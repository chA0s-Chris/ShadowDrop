// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Api.Uploads;

internal static class UploadFailure
{
    private static readonly Object RetainClaimKey = new();

    public static void RetainClaim(Exception exception) => exception.Data[RetainClaimKey] = true;

    public static Boolean ShouldRetainClaim(Exception exception) => exception.Data.Contains(RetainClaimKey);

    public static void TryLog(Action write)
    {
        try
        {
            write();
        }
        catch (Exception)
        {
            // Diagnostics must never replace a marked exception or interrupt rollback.
        }
    }
}
