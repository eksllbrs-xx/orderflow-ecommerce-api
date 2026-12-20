using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OrderFlow.Domain.Cart;
using OrderFlow.Domain.Catalog;
using OrderFlow.Domain.Orders;
using OrderFlow.Domain.Users;

namespace OrderFlow.Api.Data.Configurations;

internal sealed class CartItemConfiguration : IEntityTypeConfiguration<CartItem>
{
    public void Configure(EntityTypeBuilder<CartItem> builder)
    {
        builder.ToTable("cart_items");
        builder.HasKey(c => new { c.UserId, c.ProductId });
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Product>().WithMany().HasForeignKey(c => c.ProductId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class OrderConfiguration : IEntityTypeConfiguration<Order>
{
    public void Configure(EntityTypeBuilder<Order> builder)
    {
        builder.ToTable("orders");
        builder.HasKey(o => o.Id);
        builder.Property(o => o.Id).ValueGeneratedNever();
        builder.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(o => o.Total).HasPrecision(12, 2);
        builder.Property(o => o.Version).IsConcurrencyToken();
        builder.HasOne<User>().WithMany().HasForeignKey(o => o.CustomerId).OnDelete(DeleteBehavior.Restrict);

        builder.ComplexProperty(o => o.ShipTo, a =>
        {
            a.Property(x => x.FullName).HasColumnName("ShipToName").HasMaxLength(100);
            a.Property(x => x.Line1).HasColumnName("ShipToLine1").HasMaxLength(200);
            a.Property(x => x.City).HasColumnName("ShipToCity").HasMaxLength(100);
            a.Property(x => x.PostalCode).HasColumnName("ShipToPostalCode").HasMaxLength(20);
            a.Property(x => x.Phone).HasColumnName("ShipToPhone").HasMaxLength(30);
        });

        builder.HasMany(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(o => o.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasMany(o => o.History).WithOne().HasForeignKey(h => h.OrderId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(o => o.History).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.Property(o => o.PaymentId).HasMaxLength(Order.PaymentIdMaxLength);
        builder.Property(o => o.CheckoutUrl).HasMaxLength(Order.CheckoutUrlMaxLength);
        builder.Property(o => o.Carrier).HasMaxLength(Order.CarrierMaxLength);
        builder.Property(o => o.TrackingNumber).HasMaxLength(Order.TrackingNumberMaxLength);
        builder.HasIndex(o => o.PaymentId).IsUnique(); // one payment per order (NULLs allowed until payment starts)

        builder.HasIndex(o => new { o.CustomerId, o.CreatedUtc });
        builder.HasIndex(o => new { o.Status, o.ExpiresUtc }); // the expiry worker's query
        builder.HasIndex(o => o.CreatedUtc); // reports: orders created in a range
    }
}

internal sealed class OrderLineConfiguration : IEntityTypeConfiguration<OrderLine>
{
    public void Configure(EntityTypeBuilder<OrderLine> builder)
    {
        builder.ToTable("order_lines");
        builder.HasKey(l => new { l.OrderId, l.ProductId });
        builder.Property(l => l.ProductId).ValueGeneratedNever();
        builder.Property(l => l.Sku).HasMaxLength(Product.SkuMaxLength);
        builder.Property(l => l.Name).HasMaxLength(Product.NameMaxLength);
        builder.Property(l => l.UnitPrice).HasPrecision(10, 2);
        builder.Ignore(l => l.LineTotal);

        // No foreign key to products: an order keeps its snapshot even if the product changes.
        builder.HasIndex(l => l.ProductId);
    }
}

internal sealed class OrderStatusChangeConfiguration : IEntityTypeConfiguration<OrderStatusChange>
{
    public void Configure(EntityTypeBuilder<OrderStatusChange> builder)
    {
        builder.ToTable("order_history");
        builder.HasKey(h => h.Id);
        builder.Property(h => h.From).HasConversion<string>().HasMaxLength(20);
        builder.Property(h => h.To).HasConversion<string>().HasMaxLength(20);
        builder.Property(h => h.Actor).HasMaxLength(Order.ActorMaxLength);
        builder.HasIndex(h => new { h.To, h.AtUtc, h.OrderId }); // reports: orders paid / refunded in a range
    }
}

internal sealed class IdempotencyRecordConfiguration : IEntityTypeConfiguration<IdempotencyRecord>
{
    public void Configure(EntityTypeBuilder<IdempotencyRecord> builder)
    {
        builder.ToTable("idempotency_keys");
        builder.HasKey(r => new { r.UserId, r.Key });
        builder.Property(r => r.Key).HasMaxLength(IdempotencyRecord.KeyMaxLength);
        builder.Property(r => r.RequestHash).HasMaxLength(64).IsFixedLength();
        // longtext, not json: MySQL normalises json values (key order, spacing), and a replay must be byte-identical.
        builder.Property(r => r.ResponseBody).HasColumnType("longtext");
        builder.Property(r => r.Location).HasMaxLength(200);
        builder.HasIndex(r => r.CreatedUtc); // cleanup of old keys
        builder.Ignore(r => r.IsComplete);
    }
}

internal sealed class ProcessedWebhookConfiguration : IEntityTypeConfiguration<ProcessedWebhook>
{
    public void Configure(EntityTypeBuilder<ProcessedWebhook> builder)
    {
        builder.ToTable("processed_webhooks");
        builder.HasKey(w => w.EventId);
        builder.Property(w => w.EventId).HasMaxLength(ProcessedWebhook.EventIdMaxLength);
        builder.Property(w => w.Type).HasMaxLength(ProcessedWebhook.TypeMaxLength);
        builder.Property(w => w.Outcome).HasMaxLength(100);
    }
}
