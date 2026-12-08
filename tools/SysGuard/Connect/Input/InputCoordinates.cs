namespace SysGuard.Connect;

/// <summary>
/// Conversão de coordenada relativa (0..1 do monitor de destino) para o espaço absoluto do
/// <c>SendInput</c> (0..65535). Pura de propósito: é a conta que erra e faz o cursor pular para o canto.
/// </summary>
internal static class InputCoordinates
{
    public const int AbsoluteMax = 65535;

    public static double Clamp01(double value) => value switch
    {
        < 0 => 0,
        > 1 => 1,
        double.NaN => 0,
        _ => value,
    };

    public static (int X, int Y) ToAbsolute(double relativeX, double relativeY) =>
        ((int)Math.Round(Clamp01(relativeX) * AbsoluteMax),
         (int)Math.Round(Clamp01(relativeY) * AbsoluteMax));
}
