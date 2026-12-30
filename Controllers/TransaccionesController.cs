using AutoMapper;
using DonFlorito.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using DonFlorito.Util;
using System.Transactions;
using DonFlorito.Models.Enum;
using Microsoft.EntityFrameworkCore;
using DonFlorito.DTO;
namespace DonFlorito.Controllers
{
    [ApiController]
    [Route("api/transacciones")]
    public class TransaccionesController : ControllerBase
    {

        private readonly ILogger<SessionController> _logger;
        private readonly DonFloritoContext BD;
        private readonly IMapper Mapper;
        private readonly Utils Util;

        public TransaccionesController(ILogger<SessionController> logger, DonFloritoContext context, IMapper mapper, Utils utils)
        {
            BD = context;
            _logger = logger;
            Mapper = mapper;
            Util = utils;
        }

        [AllowAnonymous]
        [Route("commit")]
        [HttpPost]
        public async Task<ActionResult> Commit([FromForm] string token_ws)
        {
            using (TransactionScope transactionScope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            {

                try
                {
                        var respuesta = Util.Commit(token_ws);

                        Voucher vc = Mapper.Map<Voucher>(respuesta);

                        OrdenCompra orden = BD.OrdenCompra.Where(t => t.Id == long.Parse(vc.BuyOrder)).Include(t => t.IdReservaNavigation).FirstOrDefault();

                        Reserva reserva = BD.Reserva.Where(r => r.Id == orden.IdReserva)
                            .Include(r => r.IdEstadoReservaNavigation)
                            .Include(r => r.IdPersonaNavigation)
                            .Include(r => r.ReservaServicio).ThenInclude(rs => rs.IdPrecioServicioNavigation).ThenInclude(rs => rs.ReservaServicio).ThenInclude(rs => rs.IdServicioNavigation)
                            .Include(r => r.OrdenCompra).ThenInclude(oc => oc.Voucher)
                            .FirstOrDefault();

                        List<OrdenCompra> ordenes = reserva.OrdenCompra.ToList();

                        switch (vc.ResponseCode)
                        {
                            case 0:
                                //crear reserva
                                reserva.IdEstadoReserva = (long)EnumEstadoReserva.Confirmada;
                                reserva.FechaConfirmacion = DateTime.Now;
                                await Util.EnviarCorreoReservaPagada(reserva,vc);
                                break;
                            default:
                                // fallo del pago
                                reserva.IdEstadoReserva = (long)EnumEstadoReserva.Anulada;
                                reserva.IsEnabled = false;                     
                                break;
                        }

                        vc.IdOrdenCompra = orden.Id;
                        vc.Fecha = DateTime.Now;

                        BD.Voucher.Add(vc);
                        BD.SaveChanges();
                }
                catch (Exception ex)
                {
                    return BadRequest(ex);
                }
                await BD.SaveChangesAsync();
                transactionScope.Complete();
                return Ok();
            }

        }

        [AllowAnonymous]
        [Route("usaEnlace")]
        [HttpPost]
        public async Task<ActionResult<ReservaDTO>> usaEnlace([FromBody] ReservaDTO reserva)
        {

            if(reserva == null)
            {
                return NotFound("Sin reserva");
            }

            var OrdenCompra = reserva.OrdenCompra.OrderByDescending(o=>o.Fecha).FirstOrDefault();
            if(OrdenCompra != null)
            {
                OrdenCompra.IsUsed = true;
            }

            if (reserva.OrdenCompra.Count >= 3){//LIMITE DE INTENTOS
                reserva.IdEstadoReserva = (long)EnumEstadoReserva.Anulada;
            }
            else
            {
                OrdenCompraDTO OrdenDTO = Mapper.Map<OrdenCompraDTO>(await Util.NuevaOrdenCompra(reserva));
                reserva.OrdenCompra.Add(OrdenDTO);
                reserva.IdOrdenCompra = OrdenDTO.Id;


            }
            await BD.SaveChangesAsync();
            reserva.OrdenCompra = reserva.OrdenCompra.OrderByDescending(o => o.Fecha).ToList();
            return reserva;
        }

        // La guia de Webpay Plus asegura el estado de una transaccion solo durante los 7 dias siguientes a su creacion.
        private const int DiasConsultaTransbank = 7;

        /// <summary>Ordenes de compra creadas en el mes, con lo registrado en la base (no consulta a Transbank).</summary>
        [Authorize]
        [Route("getTransacciones")]
        [HttpGet]
        public async Task<ActionResult<List<TransaccionDTO>>> getTransacciones(int anio, int mes)
        {
            if (anio < 2000 || anio > 9998 || mes < 1 || mes > 12)
            {
                return BadRequest("Per\u00edodo no v\u00e1lido.");
            }

            var desde = new DateTime(anio, mes, 1);
            var hasta = desde.AddMonths(1);

            return await ProyectarTransacciones(BD.OrdenCompra.Where(o => o.Fecha >= desde && o.Fecha < hasta))
                .OrderByDescending(t => t.Fecha)
                .ToListAsync();
        }

        /// <summary>Consulta a Transbank el estado actual de una orden. Es solo lectura: no modifica la reserva ni el voucher.</summary>
        [Authorize]
        [Route("getEstadoTransbank/{IdOrden:long}")]
        [HttpGet]
        public async Task<ActionResult<TransaccionDTO>> getEstadoTransbank(long IdOrden)
        {
            var orden = await BD.OrdenCompra.AsNoTracking()
                .Where(o => o.Id == IdOrden)
                .Select(o => new { o.Token, o.Fecha })
                .FirstOrDefaultAsync();

            if (orden == null)
            {
                return NotFound("No se encontr\u00f3 la orden " + IdOrden + ".");
            }
            if (string.IsNullOrEmpty(orden.Token))
            {
                return BadRequest("La orden no tiene una transacci\u00f3n asociada en Transbank.");
            }

            EstadoPagoDTO estado;
            try
            {
                var respuesta = Util.Check(orden.Token);
                estado = new EstadoPagoDTO
                {
                    Status = respuesta.Status,
                    ResponseCode = respuesta.ResponseCode,
                    Amount = respuesta.Amount,
                    Balance = respuesta.Balance,
                    AuthorizationCode = respuesta.AuthorizationCode,
                    CardNumber = respuesta.CardDetail?.CardNumber,
                    PaymentTypeCode = respuesta.PaymentTypeCode,
                    InstallmentsNumber = respuesta.InstallmentsNumber,
                    InstallmentsAmount = respuesta.InstallmentsAmount,
                    Vci = respuesta.Vci,
                    Fecha = respuesta.TransactionDate
                };
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Transbank no entrego el estado de la orden {IdOrden}", IdOrden);

                // Siempre 400: un 401 de Transbank reenviado tal cual cerraria la sesion del administrador.
                if (orden.Fecha < DateTime.Now.AddDays(-DiasConsultaTransbank))
                {
                    return BadRequest("Transbank no entreg\u00f3 el estado. La orden tiene m\u00e1s de " + DiasConsultaTransbank + " d\u00edas: rev\u00edsala en el portal de Transbank.");
                }
                return BadRequest("Transbank no entreg\u00f3 el estado: " + ex.Message);
            }

            // La reserva se lee despues de consultar, por si el pago se confirmo entremedio.
            var transaccion = await ProyectarTransacciones(BD.OrdenCompra.Where(o => o.Id == IdOrden)).FirstAsync();
            transaccion.Transbank = estado;
            return transaccion;
        }

        private static IQueryable<TransaccionDTO> ProyectarTransacciones(IQueryable<OrdenCompra> ordenes)
        {
            var limite = DateTime.Now.AddDays(-DiasConsultaTransbank);
            return ordenes.AsNoTracking().Select(o => new TransaccionDTO
            {
                Id = o.Id,
                Fecha = o.Fecha,
                IdReserva = o.IdReserva,
                IdEstadoReserva = o.IdReserva == null ? null : o.IdReservaNavigation.IdEstadoReserva,
                Cliente = o.IdReserva == null ? null : o.IdReservaNavigation.IdPersonaNavigation.Nombre + " " + o.IdReservaNavigation.IdPersonaNavigation.ApellidoPaterno,
                Consultable = o.Token != null && o.Token != "",
                EnPlazo = o.Fecha >= limite,
                Registrado = o.Voucher.OrderByDescending(v => v.Fecha).Select(v => new EstadoPagoDTO
                {
                    Status = v.Status,
                    ResponseCode = v.ResponseCode,
                    Amount = v.Amount,
                    Balance = v.Balance,
                    AuthorizationCode = v.AuthorizationCode,
                    CardNumber = v.CardNumber,
                    PaymentTypeCode = v.PaymentTypeCode,
                    InstallmentsNumber = v.InstallmentsNumber,
                    InstallmentsAmount = v.InstallmentsAmount,
                    Vci = v.Vci,
                    Fecha = v.Fecha
                }).FirstOrDefault()
            });
        }
    }
}
