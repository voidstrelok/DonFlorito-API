using AutoMapper;
using DonFlorito.DTO;
using DonFlorito.Models;
using DonFlorito;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using DonFlorito.Models.Enum;
using Transbank.Webpay.WebpayPlus;
using Transbank.Webpay.WebpayPlus.Responses;
using Transbank.Common;
using Transbank.Webpay.Common;
using System.Transactions;
using Transaction = Transbank.Webpay.WebpayPlus.Transaction;
using DonFlorito.Util;
using System.Resources;
using Rut;
using MimeKit;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.Mvc.Razor;
using DonFlorito.Services;

namespace DonFlorito.Controllers
{
    [ApiController]
    [Route("api/reservas")]
    public class ReservasController : ControllerBase
    {

        private readonly ILogger<SessionController> _logger;
        private readonly DonFloritoContext BD;
        private readonly IMapper Mapper;
        private readonly Utils Util;
        private readonly PersonaService PersonaService;

        public ReservasController(ILogger<SessionController> logger, DonFloritoContext context, IMapper mapper, Utils util, PersonaService personaService)
        {
            BD = context;
            _logger = logger;
            Mapper = mapper;
            Util = util;
            PersonaService = personaService;
        }

        [HttpPost]
        public async Task<ActionResult<ReservaDTO>> NuevaReserva([FromBody] ReservaCreacionDTO reserva)
        {
            //reservas deshabilitadas al momento
            if(!BD.Parametros.FirstOrDefault().ReservasEnabled)
            {
                return BadRequest("El sistema de reservas est� deshabilitado");
            }

            if (reserva == null)
            {
                return BadRequest("Sin datos");
            }
            //TODO postear persona aca
            if (reserva.IdPersona == null && reserva.PersonaCreacion == null)
            {
                return BadRequest("Sin datos de persona.");
            }

            var resultadoPersona = await PersonaService.ObtenerOCrearPersonaAsync(reserva.IdPersona, reserva.PersonaCreacion);
            if (resultadoPersona.Error != null)
            {
                if (resultadoPersona.Error is ObjectResult errorConDetalle)
                {
                    return StatusCode(errorConDetalle.StatusCode ?? 400, errorConDetalle.Value);
                }
                return BadRequest();
            }
            var IdPersona = resultadoPersona.IdPersona;
            using (TransactionScope transactionScope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            {
                try
                {
                    

                    List<ReservaServicio> reservaServicios = new List<ReservaServicio>();
                    foreach (var serv in reserva.ReservaServicio)
                    {
                        reservaServicios.Add(new ReservaServicio()
                        {
                            IdServicio = serv.IdServicio,
                            IdPrecioServicio = serv.IdPrecioServicio,
                            Cantidad = serv.Cantidad,
                            HoraComienzo = serv.HoraComienzo,

                        });
                    }

                    Reserva NReserva = new Reserva()
                    {
                        IdEstadoReserva = (long)EnumEstadoReserva.PagoPendiente,
                        IdPersona = IdPersona,
                        FechaReserva = reserva.FechaReserva,
                        FechaIngreso = DateTime.Now,
                        FechaCancelacion = null,
                        FechaConfirmacion = null,
                        Comentario = "",
                        IsEnabled = true,
                        ReservaServicio = reservaServicios,
                    };
                    
                    BD.Reserva.Add(NReserva);
                    await BD.SaveChangesAsync();

                    NReserva = BD.Reserva.Where(r => r.Id == NReserva.Id)
                        .Include(r => r.ReservaServicio).ThenInclude(rs => rs.IdPrecioServicioNavigation)
                        .Include(r => r.ReservaServicio).ThenInclude(rs => rs.IdServicioNavigation)
                        .Include(r=> r.IdEstadoReservaNavigation)
                        .FirstOrDefault();

                    var Fecha = NReserva.FechaReserva;
                    var errorLineas = TiposServicio.ValidarLineas(NReserva.ReservaServicio.ToList(), Fecha);
                    if (errorLineas != null)
                    {
                        return BadRequest(errorLineas);
                    }
                    
                    
                    
                        
                    //comprueba reserva valida
                    foreach (var ReservaServicio in NReserva.ReservaServicio)
                    {
                        var Servicio = ReservaServicio.IdServicioNavigation;

                        //servicio deshabilitado
                        if (!ReservaServicio.IdServicioNavigation.IsEnabled)
                        {
                            return BadRequest("Uno o m�s servicios no est�n disponibles. Favor intente reservar nuevamente.");
                        }
                        //servicio con fecha ocupada
                        if (TiposServicio.EsCancha(Servicio.IdTipoServicio))
                        {

                            
                            var reservas = BD.ReservaServicio.Where(rs =>
                            rs.IdReserva != NReserva.Id &&
                            rs.IdServicio == Servicio.Id
                            && rs.IdReservaNavigation.FechaReserva.Date == Fecha
                            && rs.IdReservaNavigation.IsEnabled
                            && (rs.IdReservaNavigation.IdEstadoReserva == (long)EnumEstadoReserva.Confirmada))
                                .OrderBy(rs => rs.HoraComienzo)
                                .ToList();

                            var reservasEsp = BD.ReservasEspeciales.Where(re => (re.FechaComienzo.Date <= Fecha || re.FechaTermino >= Fecha) && (re.IsCanchas || re.IsCamping || re.IdServicio == Servicio.Id) && re.IsEnabled).ToList();

                            var ListaReservas = Util.ObtenerEventos(reservas, reservasEsp, Fecha);
                            if (ListaReservas.Count > 0)
                            {
                                var InicioReserva = Fecha.AddMinutes(ReservaServicio.HoraComienzo.Value.TimeOfDay.TotalMinutes);
                                var FinReserva = InicioReserva.AddMinutes((double)(ReservaServicio.IdPrecioServicioNavigation.Minutos * ReservaServicio.Cantidad));

                                foreach (var evento in ListaReservas)
                                {
                                    if ((InicioReserva.TimeOfDay >= evento.HoraComienzo.TimeOfDay && InicioReserva.TimeOfDay < evento.HoraFinal.TimeOfDay) || //reserva comienza en medio de evento
                                        (InicioReserva.TimeOfDay < evento.HoraComienzo.TimeOfDay && FinReserva.TimeOfDay > evento.HoraComienzo.TimeOfDay) || //reserva tiene evento en medio
                                        (InicioReserva.TimeOfDay >= evento.HoraComienzo.TimeOfDay && FinReserva.TimeOfDay <= evento.HoraFinal.TimeOfDay))   //reserva entre evento
                                    {
                                        return BadRequest("El horario de su reserva dej� de estar disponible. Favor intente reservar en otro horario.");
                                    }
                                }

                            }
                        }

                    }
                    
                    //Util.EnviarCorreoPagarReserva(NReserva);                    

                    ReservaDTO ReservaDTO = Mapper.Map<ReservaDTO>(NReserva);
                    return ReservaDTO;
                }
                catch (Exception ex)
                {
                    transactionScope.Dispose();
                    return BadRequest(ex.Message);
                }
            } 
            
        }

        // Una reserva pendiente ocupa su horario mientras se cobra. Webpay cierra el formulario mucho antes.
        private const int MinutosBloqueoPendiente = 10;
        private const string PagoRechazado = "El pago ha fallado o ha sido rechazado, favor intente nuevamente. (Payment Rejected or Failed)";
        private const string PagoSinReserva = "Recibimos tu pago, pero no pudimos completar la reserva. No vuelvas a pagar: contáctanos e indica la orden ";

        /// <summary>
        /// Confirma el pago al volver de Webpay. La reserva se guarda como pendiente antes de cobrar, así un pago
        /// cobrado siempre queda asociado a una reserva. Se puede repetir con el mismo token: retoma donde quedó.
        /// Responde 409 cuando el dinero pudo haberse cobrado y el cliente NO debe volver a pagar.
        /// </summary>
        [Route("ConfirmarReserva/{token_ws}")]
        [HttpPost]
        public async Task<ActionResult<ReservaDTO>> ConfirmarReserva([FromBody] ReservaDTO reserva, string token_ws)
        {
            if (reserva == null || string.IsNullOrEmpty(token_ws))
            {
                return BadRequest("Sin datos");
            }
            if (reserva.Persona == null)
            {
                return BadRequest("Sin datos de persona.");
            }

            var Orden = await BD.OrdenCompra.AsNoTracking().FirstOrDefaultAsync(o => o.Id == reserva.IdOrdenCompra);
            if (Orden == null || !string.Equals(Orden.Token, token_ws))
            {
                return BadRequest("Error en la orden de compra");
            }

            // Dos llamadas simultaneas por la misma orden (recarga, doble pestaña) podrian cobrar y anular a la vez.
            if (!OrdenesEnProceso.TryAdd(Orden.Id, 0))
            {
                return Conflict("Este pago ya se está procesando. Espera un momento y vuelve a verificar.");
            }
            try
            {
                return await ProcesarPago(reserva, Orden.Id, token_ws);
            }
            finally
            {
                OrdenesEnProceso.TryRemove(Orden.Id, out _);
            }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> OrdenesEnProceso = new();

        private async Task<ActionResult<ReservaDTO>> ProcesarPago(ReservaDTO reserva, long IdOrden, string token_ws)
        {
            // Se lee de nuevo: otra llamada pudo terminar justo antes de tomar el turno.
            var Orden = await BD.OrdenCompra.AsNoTracking().FirstAsync(o => o.Id == IdOrden);
            var existente = await CargarReserva(Orden.IdReserva);
            if (existente?.IdEstadoReserva == (long)EnumEstadoReserva.Confirmada)
            {
                return Mapper.Map<ReservaDTO>(existente);
            }

            CommitResponse pago;
            try
            {
                pago = Util.Check(token_ws);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Orden {IdOrden}: Transbank no entrego el estado antes de cobrar", Orden.Id);
                return Conflict("No pudimos comunicarnos con Transbank para verificar tu pago. Espera un momento y vuelve a verificar.");
            }

            long IdReserva;
            if (existente == null)
            {
                string? error;
                for (var intento = 1; ; intento++)
                {
                    try
                    {
                        (IdReserva, error) = await CrearReservaPendiente(reserva, Orden.Id, pago.Amount);
                        break;
                    }
                    catch (Exception ex)
                    {
                        BD.ChangeTracker.Clear();
                        if (intento < 5)
                        {
                            // Reservas simultaneas pueden chocar en la base (deadlock); la espera al azar las separa.
                            await Task.Delay(Random.Shared.Next(100, 500));
                            continue;
                        }
                        _logger.LogError(ex, "Orden {IdOrden}: no se pudo guardar la reserva pendiente", Orden.Id);
                        (IdReserva, error) = (0, "No pudimos guardar la reserva. Favor intente nuevamente.");
                        break;
                    }
                }
                BD.ChangeTracker.Clear();

                if (error != null)
                {
                    if (!EstaPagada(pago))
                    {
                        return BadRequest(error); // aun no se cobra
                    }
                    _logger.LogCritical("Orden {IdOrden}: pago cobrado sin reserva. Motivo: {Error}", Orden.Id, error);
                    await RegistrarVoucherSinReserva(Orden.Id, pago);
                    return Conflict(PagoSinReserva + Orden.Id + ".");
                }
            }
            else
            {
                IdReserva = existente.Id;
                if (existente.IdEstadoReserva != (long)EnumEstadoReserva.PagoPendiente)
                {
                    return EstaPagada(pago) ? Conflict(PagoSinReserva + Orden.Id + ".") : BadRequest(PagoRechazado);
                }
                if (!EstaPagada(pago) && existente.FechaIngreso < DateTime.Now.AddMinutes(-MinutosBloqueoPendiente))
                {
                    // El horario ya se libero: no se cobra.
                    await ResolverReserva(IdReserva, Orden.Id, pago, false);
                    return BadRequest("El tiempo para pagar esta reserva terminó. Favor intente reservar nuevamente.");
                }
            }

            if (pago.Status == "INITIALIZED")
            {
                try
                {
                    pago = Util.Commit(token_ws);
                }
                catch (Exception ex)
                {
                    // El cobro pudo hacerse aunque se perdiera la respuesta: se pregunta el estado antes de decidir.
                    _logger.LogWarning(ex, "Orden {IdOrden}: fallo el commit, se consulta el estado", Orden.Id);
                    try
                    {
                        pago = Util.Check(token_ws);
                    }
                    catch (Exception ex2)
                    {
                        _logger.LogWarning(ex2, "Orden {IdOrden}: tampoco se obtuvo el estado", Orden.Id);
                    }
                    if (pago.Status == "INITIALIZED")
                    {
                        // Sin resultado definitivo: Transbank aun podria estar cobrando. La reserva queda pendiente.
                        _logger.LogCritical("Orden {IdOrden}, reserva {IdReserva}: no se sabe si el pago se cobro", Orden.Id, IdReserva);
                        return Conflict("No pudimos verificar si tu pago se realizó. No vuelvas a pagar: espera un momento y vuelve a verificar.");
                    }
                }
            }

            var pagada = EstaPagada(pago);
            var resuelta = false;
            for (var intento = 1; ; intento++)
            {
                try
                {
                    resuelta = await ResolverReserva(IdReserva, Orden.Id, pago, pagada);
                    break;
                }
                catch (Exception ex)
                {
                    BD.ChangeTracker.Clear();
                    if (intento < 3)
                    {
                        await Task.Delay(500);
                        continue;
                    }
                    if (!pagada)
                    {
                        _logger.LogError(ex, "Orden {IdOrden}, reserva {IdReserva}: no se pudo anular tras el rechazo", Orden.Id, IdReserva);
                        break;
                    }
                    _logger.LogCritical(ex, "Orden {IdOrden}, reserva {IdReserva}: pago cobrado (autorizacion {Autorizacion}), pero no se pudo confirmar la reserva",
                        Orden.Id, IdReserva, pago.AuthorizationCode);
                    return Conflict("Recibimos tu pago, pero la confirmación está demorando. No vuelvas a pagar: espera un momento y vuelve a verificar. Tu reserva es DF" + IdReserva + ".");
                }
            }

            if (!pagada)
            {
                return BadRequest(PagoRechazado);
            }

            var NReserva = await CargarReserva(IdReserva);
            if (NReserva?.IdEstadoReserva != (long)EnumEstadoReserva.Confirmada)
            {
                return Conflict(PagoSinReserva + Orden.Id + ".");
            }

            // Solo envia el correo la llamada que confirmo. Si el correo falla, la reserva sigue siendo valida.
            if (resuelta)
            {
                try
                {
                    await Util.EnviarCorreoReservaPagada(NReserva, Mapper.Map<Voucher>(pago));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Reserva {IdReserva} confirmada, pero no se pudo enviar el correo", IdReserva);
                }
            }
            return Mapper.Map<ReservaDTO>(NReserva);
        }

        private static bool EstaPagada(CommitResponse pago) =>
            (pago.Status == "AUTHORIZED" || pago.Status == "CAPTURED") && pago.ResponseCode == 0;

        private async Task<Reserva?> CargarReserva(long? IdReserva)
        {
            if (IdReserva == null)
            {
                return null;
            }
            return await BD.Reserva.AsNoTrackingWithIdentityResolution().Where(r => r.Id == IdReserva)
                .Include(r => r.IdPersonaNavigation)
                .Include(r => r.ReservaServicio).ThenInclude(rs => rs.IdPrecioServicioNavigation)
                .Include(r => r.ReservaServicio).ThenInclude(rs => rs.IdServicioNavigation)
                .FirstOrDefaultAsync();
        }

        /// <summary>Valida y guarda la reserva pendiente, enlazada a su orden. Si algo no calza, no guarda nada.</summary>
        private async Task<(long IdReserva, string? Error)> CrearReservaPendiente(ReservaDTO reserva, long IdOrden, decimal? montoOrden)
        {
            using var transactionScope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);

            var resultadoPersona = await PersonaService.ObtenerOCrearPersonaAsync(null, new PersonaCreacionDTO
            {
                Nombre = reserva.Persona.Nombre,
                SegundoNombre = reserva.Persona.SegundoNombre,
                ApellidoPaterno = reserva.Persona.ApellidoPaterno,
                ApellidoMaterno = reserva.Persona.ApellidoMaterno,
                Email = reserva.Persona.Email,
                Telefono = reserva.Persona.Telefono,
                Rut = reserva.Persona.Rut
            });
            if (resultadoPersona.Error != null)
            {
                return (0, (resultadoPersona.Error as ObjectResult)?.Value?.ToString() ?? "Datos de persona no válidos.");
            }

            var NReserva = new Reserva()
            {
                IdEstadoReserva = (long)EnumEstadoReserva.PagoPendiente,
                IdPersona = resultadoPersona.IdPersona,
                FechaReserva = reserva.FechaReserva,
                FechaIngreso = DateTime.Now,
                Comentario = "",
                IsEnabled = true,
                ReservaServicio = reserva.ReservaServicio.Select(serv => new ReservaServicio()
                {
                    IdServicio = serv.IdServicio,
                    IdPrecioServicio = serv.IdPrecioServicio,
                    Cantidad = serv.Cantidad,
                    HoraComienzo = serv.HoraComienzo,
                }).ToList(),
            };
            BD.Reserva.Add(NReserva);
            await BD.SaveChangesAsync();

            // Carga precios y servicios de las lineas recien guardadas.
            await BD.ReservaServicio.Where(rs => rs.IdReserva == NReserva.Id)
                .Include(rs => rs.IdPrecioServicioNavigation)
                .Include(rs => rs.IdServicioNavigation)
                .LoadAsync();

            if (NReserva.ReservaServicio.Sum(l => l.IdPrecioServicioNavigation.Precio * l.Cantidad) != montoOrden)
            {
                return (0, "Error en la orden de compra. (Amount mismatch)");
            }

            var Fecha = NReserva.FechaReserva.Date;
            var errorLineas = TiposServicio.ValidarLineas(NReserva.ReservaServicio.ToList(), Fecha);
            if (errorLineas != null)
            {
                return (0, errorLineas);
            }

            var pendientesDesde = DateTime.Now.AddMinutes(-MinutosBloqueoPendiente);
            foreach (var linea in NReserva.ReservaServicio)
            {
                var Servicio = linea.IdServicioNavigation;
                if (!Servicio.IsEnabled)
                {
                    return (0, "Uno o más servicios no están disponibles. Favor intente reservar nuevamente. (Services not available anymore)");
                }
                if (!TiposServicio.EsCancha(Servicio.IdTipoServicio))
                {
                    continue;
                }
                if (linea.HoraComienzo == null)
                {
                    return (0, "Falta el horario de la reserva.");
                }

                var reservas = await BD.ReservaServicio.Where(rs =>
                        rs.IdReserva != NReserva.Id
                        && rs.IdServicio == Servicio.Id
                        && rs.IdReservaNavigation.FechaReserva == Fecha
                        && rs.IdReservaNavigation.IsEnabled
                        && (rs.IdReservaNavigation.IdEstadoReserva == (long)EnumEstadoReserva.Confirmada
                            || (rs.IdReservaNavigation.IdEstadoReserva == (long)EnumEstadoReserva.PagoPendiente && rs.IdReservaNavigation.FechaIngreso >= pendientesDesde)))
                    .Include(rs => rs.IdPrecioServicioNavigation)
                    .OrderBy(rs => rs.HoraComienzo)
                    .ToListAsync();

                var reservasEsp = await BD.ReservasEspeciales.Where(re => (re.FechaComienzo.Date <= Fecha || re.FechaTermino >= Fecha) && (re.IsCanchas || re.IsCamping || re.IdServicio == Servicio.Id) && re.IsEnabled).ToListAsync();

                var Inicio = linea.HoraComienzo.Value.TimeOfDay;
                var Fin = Fecha.Add(Inicio).AddMinutes((double)(linea.IdPrecioServicioNavigation.Minutos * linea.Cantidad)).TimeOfDay;
                foreach (var evento in Util.ObtenerEventos(reservas, reservasEsp, Fecha))
                {
                    var comienzo = evento.HoraComienzo.TimeOfDay;
                    var final = evento.HoraFinal.TimeOfDay;
                    if ((Inicio >= comienzo && Inicio < final) ||   //reserva comienza en medio de evento
                        (Inicio < comienzo && Fin > comienzo) ||    //reserva tiene evento en medio
                        (Inicio >= comienzo && Fin <= final))       //reserva entre evento
                    {
                        return (0, "El horario de su reserva dejó de estar disponible. Favor intente reservar en otro horario. (Schedule already taken)");
                    }
                }
            }

            // Solo una llamada puede enlazar su reserva a la orden (doble clic o recarga simultanea).
            var enlazadas = await BD.OrdenCompra.Where(o => o.Id == IdOrden && o.IdReserva == null)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.IdReserva, NReserva.Id));
            if (enlazadas == 0)
            {
                return (0, "Este pago ya se está procesando. Espera un momento y vuelve a verificar.");
            }

            transactionScope.Complete();
            return (NReserva.Id, null);
        }

        /// <summary>
        /// Guarda el voucher y deja la reserva pendiente como confirmada o anulada, todo o nada.
        /// Devuelve false si otra llamada ya la habia resuelto.
        /// </summary>
        private async Task<bool> ResolverReserva(long IdReserva, long IdOrden, CommitResponse pago, bool pagada)
        {
            using var transactionScope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
            var ahora = DateTime.Now;
            var pendiente = BD.Reserva.Where(r => r.Id == IdReserva && r.IdEstadoReserva == (long)EnumEstadoReserva.PagoPendiente);
            var cambiadas = pagada
                ? await pendiente.ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.IdEstadoReserva, (long)EnumEstadoReserva.Confirmada)
                    .SetProperty(r => r.FechaConfirmacion, ahora))
                : await pendiente.ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.IdEstadoReserva, (long)EnumEstadoReserva.Anulada)
                    .SetProperty(r => r.FechaCancelacion, ahora)
                    .SetProperty(r => r.IsEnabled, false));
            if (cambiadas == 0)
            {
                return false;
            }

            if (pago.Status != "INITIALIZED")
            {
                await GuardarVoucher(IdOrden, pago);
            }
            transactionScope.Complete();
            return true;
        }

        private async Task GuardarVoucher(long IdOrden, CommitResponse pago)
        {
            var vc = Mapper.Map<Voucher>(pago);
            vc.IdOrdenCompra = IdOrden;
            vc.Fecha = DateTime.Now;
            BD.Voucher.Add(vc);
            await BD.SaveChangesAsync();
        }

        private async Task RegistrarVoucherSinReserva(long IdOrden, CommitResponse pago)
        {
            try
            {
                if (!await BD.Voucher.AnyAsync(v => v.IdOrdenCompra == IdOrden))
                {
                    await GuardarVoucher(IdOrden, pago);
                }
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "Orden {IdOrden}: no se pudo guardar el voucher del pago cobrado", IdOrden);
            }
        }

        [Route("getReservacionesByServicio")]
        [HttpPost]
        //traer reservaciones por servicio para elegir el horario????
        public List<ReservaDTO> getReservacionesByServicio([FromForm] long IdTipoServicio, [FromForm] string FechaReserva)
        {
            var Fecha = DateTime.Parse(FechaReserva);

            var Reservas = BD.ReservaServicio
                .Where(rs => rs.IdServicioNavigation.IdTipoServicio == IdTipoServicio)
                .Select(r => r.IdReservaNavigation)
                .Where(r => r.FechaReserva.Date == Fecha.Date).ToList();

            List<ReservaDTO> NReserva = Reservas.Select(r => Mapper.Map<ReservaDTO>(r)).ToList();
            return NReserva;
        }

        [Route("getById/{IdReserva:long}")]
        [HttpGet]
        public async Task<ActionResult<ReservaDTO>> getById(long IdReserva)
        {

            Reserva reserva = BD.Reserva.Where(r => r.Id == IdReserva)
                .Include(r => r.IdEstadoReservaNavigation)
                .Include(r => r.IdPersonaNavigation)
                .Include(r => r.ReservaServicio).ThenInclude(rs => rs.IdPrecioServicioNavigation).ThenInclude(rs => rs.ReservaServicio).ThenInclude(rs => rs.IdServicioNavigation)
                .Include(r => r.OrdenCompra).ThenInclude(oc => oc.Voucher)
                .FirstOrDefault();

           
            if (reserva == null)
            {
                return NotFound("No se encontr� la reserva :"+IdReserva);
            }
            ReservaDTO NReserva = Mapper.Map<ReservaDTO>(reserva);

            return NReserva;
        }

        [Route("getLinkQR/{IdReserva:long}")]
        [HttpGet]
        public FileContentResult getQR(long IdReserva)
        {
            return File(Util.GenLinkQr(IdReserva), "image/png");
        }

        [Authorize]
        [Route("getReservas")]
        [HttpGet]
        public async Task<ActionResult<List<ReservaDTO>>> getReservas(int anio, int mes, int pagina = 1, int porPagina = 50)
        {
            pagina = pagina < 1 ? 1 : pagina;
            porPagina = porPagina < 1 ? 50 : porPagina;
            var reservas = await BD.Reserva.Where(r => r.FechaReserva.Month == mes && r.FechaReserva.Year == anio)
                .Include(r => r.IdEstadoReservaNavigation)
                .Include(r => r.IdPersonaNavigation)
                .Include(r => r.ReservaServicio).ThenInclude(rs => rs.IdPrecioServicioNavigation).ThenInclude(rs => rs.ReservaServicio).ThenInclude(rs => rs.IdServicioNavigation)
                .Include(r => r.OrdenCompra).ThenInclude(oc => oc.Voucher)
                .OrderByDescending(r => r.FechaIngreso)
                .Skip((pagina - 1) * porPagina)
                .Take(porPagina)
                .ToListAsync();

            List<ReservaDTO> ReservasDTO = reservas.Select(r=> Mapper.Map<ReservaDTO>(r)).ToList();

            return ReservasDTO;
        }

        [Authorize]
        [Route("getReservasEspeciales")]
        [HttpGet]
        public ActionResult<List<ReservaEspecialDTO>> getReservasEspeciales(int anio, int mes)
        {
            var reservas = BD.ReservasEspeciales.Where(r => r.IsEnabled && (r.FechaComienzo.Month == mes && r.FechaComienzo.Year == anio) || (r.FechaTermino.Month == mes && r.FechaTermino.Year == anio))
                .Include(r => r.IdServicioNavigation)
                .Include(r => r.IdTipoServicioNavigation)
                .OrderByDescending(r=> r.Id)
                .ToList();

            List<ReservaEspecialDTO> ReservasDTO = reservas.Select(r => Mapper.Map<ReservaEspecialDTO>(r)).ToList();
            ReservasDTO = ReservasDTO.Where(r => r.IsEnabled).ToList();
            return ReservasDTO;
        }

        [Authorize]
        [Route("CancelarReserva")]
        [HttpPatch]
        public async Task<ActionResult> CancelarReserva(long IdReserva)
        {
            var reserva = BD.Reserva.Where(r => r.Id == IdReserva).Include(r=>r.IdPersonaNavigation).FirstOrDefault();

            if (reserva == null)
            {
                return BadRequest("Reserva inv�lida.");
            }
            if (reserva.FechaReserva.Date < DateTime.Now.Date)
            {
                return BadRequest("La fecha de la reserva ya ha pasado.");
            }
            reserva.IdEstadoReserva = (long)EnumEstadoReserva.Anulada;
            reserva.FechaCancelacion = DateTime.Now;
            BD.SaveChanges();
            await Util.EnviarCorreoReservaCancelada(reserva);
            return Ok();
        }

        [Authorize]
        [Route("IngresarReservaEspecial")]
        [HttpPost]
        public ActionResult IngresarReservaEspecial([FromBody] ReservaEspecialCreacionDTO reserva)
        {

            if(reserva == null)
            {
                return BadRequest("Datos no v�lidos.");
            }

            if(reserva.FechaComienzo >= reserva.FechaTermino)
            {
                return BadRequest("Fechas no v�lidas.");
            }

            var NReserva = new ReservasEspeciales
            {
                FechaComienzo = reserva.FechaComienzo,
                FechaTermino = reserva.FechaTermino,
                IdServicio =(reserva.IsCamping || reserva.IsCanchas) ? null:reserva.IdServicio,
                IdTipoServicio = (reserva.IsCamping || reserva.IsCanchas) ? null : reserva.IdTipoServicio,
                IsCamping= reserva.IsCamping,
                IsCanchas=reserva.IsCanchas,
                IsEnabled = true
            };

            BD.ReservasEspeciales.Add(NReserva);
            BD.SaveChanges();
            return Ok();
        }

        [Authorize]
        [Route("CancelarReservaEspecial")]
        [HttpPatch]
        public ActionResult CancelarReservaEspecial(long IdReserva)
        {
            var reserva = BD.ReservasEspeciales.Where(r => r.Id == IdReserva).FirstOrDefault();
            if (reserva == null)
            {
                return BadRequest("Reserva inv�lida.");
            }
            reserva.IsEnabled = false;
            BD.SaveChanges();

            return Ok();
        }
    }
}
