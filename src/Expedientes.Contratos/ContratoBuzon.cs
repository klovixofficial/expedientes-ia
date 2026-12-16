namespace Expedientes.Contratos;

/// <summary>Un evento tal y como lo guarda el buzón, con su posición en el tema.</summary>
public sealed record EventoConOffset(long Offset, SobreEvento Evento);

/// <summary>Respuesta de <c>POST /temas/{tema}/eventos</c>.</summary>
/// <param name="Duplicado">Verdadero si el Id ya existía: no se ha añadido nada y se devuelve el offset original.</param>
public sealed record RespuestaPublicacion(long Offset, bool Duplicado);

/// <summary>Respuesta de <c>GET /temas/{tema}/eventos</c>.</summary>
/// <param name="Siguiente">Offset desde el que pedir el próximo lote.</param>
public sealed record RespuestaLectura(IReadOnlyList<EventoConOffset> Eventos, long Siguiente);
