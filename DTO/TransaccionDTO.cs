namespace DonFlorito.DTO
{
    /// <summary>
    /// Una orden de compra (intento de pago) para el panel de administración.
    /// No incluye el token de Webpay: permite confirmar el pago y no debe salir de la API.
    /// </summary>
    public class TransaccionDTO
    {
        public long Id { get; set; }
        public DateTime Fecha { get; set; }
        /// <summary>Null si el pago nunca llegó a generar una reserva.</summary>
        public long? IdReserva { get; set; }
        public long? IdEstadoReserva { get; set; }
        public string? Cliente { get; set; }
        /// <summary>False si Transbank nunca entregó un token para esta orden.</summary>
        public bool Consultable { get; set; }
        /// <summary>Dentro de los días en que Transbank asegura responder el estado.</summary>
        public bool EnPlazo { get; set; }
        /// <summary>Lo que se guardó al confirmar el pago. No refleja devoluciones posteriores.</summary>
        public EstadoPagoDTO? Registrado { get; set; }
        /// <summary>Respuesta de Transbank en este momento. Solo viene al consultar una orden.</summary>
        public EstadoPagoDTO? Transbank { get; set; }
    }

    public class EstadoPagoDTO
    {
        public string? Status { get; set; }
        public long? ResponseCode { get; set; }
        public decimal? Amount { get; set; }
        public decimal? Balance { get; set; }
        public string? AuthorizationCode { get; set; }
        public string? CardNumber { get; set; }
        public string? PaymentTypeCode { get; set; }
        public long? InstallmentsNumber { get; set; }
        public decimal? InstallmentsAmount { get; set; }
        public string? Vci { get; set; }
        public DateTime? Fecha { get; set; }
    }
}
