using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneSeat.Core.Users;

namespace OneSeat.Infrastructure.Persistence.Configurations;

public class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> b)
    {
        b.ToTable("users");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.Email).HasColumnName("email").HasColumnType("text").IsRequired();
        b.Property(x => x.PasswordHash).HasColumnName("password_hash").HasColumnType("text").IsRequired();
        b.Property(x => x.Role).HasColumnName("role").HasColumnType("text").IsRequired();
        b.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz").HasDefaultValueSql("now()");
        b.HasIndex(x => x.Email).IsUnique();
    }
}
