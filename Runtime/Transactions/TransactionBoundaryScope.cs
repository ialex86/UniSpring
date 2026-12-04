using System;

namespace UniSpring.Transactions
{
    /// <summary>Shared explicit boundary and transaction advice ownership. Commit or rollback exactly once;
    /// release the store before delivering synchronization callbacks. Use only in its owning flow.</summary>
    internal sealed class TransactionBoundaryScope : ITransaction
    {
        private readonly ITransaction m_Transaction;
        private readonly TransactionSynchronization.Boundary m_Boundary;
        private bool m_Finished;
        private bool m_Disposed;

        public TransactionBoundaryScope(ITransaction transaction)
        {
            m_Transaction = transaction ?? throw new ArgumentNullException(nameof(transaction));
            m_Boundary = TransactionSynchronization.Enter();
        }

        public void Commit()
        {
            if (m_Disposed)
                throw new ObjectDisposedException(nameof(TransactionBoundaryScope));
            if (m_Finished)
                return;
            m_Finished = true;
            try { m_Transaction.Commit(); }
            catch { m_Boundary.RolledBack(); throw; }
        }

        public void Rollback()
        {
            if (m_Disposed)
                throw new ObjectDisposedException(nameof(TransactionBoundaryScope));
            if (m_Finished)
                return;
            m_Finished = true;
            m_Boundary.RolledBack();
            m_Transaction.Rollback();
        }

        public void Dispose()
        {
            if (m_Disposed)
                return;
            Exception primary = null;
            try { if (!m_Finished) Rollback(); }
            catch (Exception error) { primary = error; throw; }
            finally
            {
                m_Disposed = true;
                try { m_Transaction.Dispose(); }
                catch (Exception error) when (primary != null)
                { primary.Data["UniSpring.Transaction.DisposeFailure"] = error.ToString(); }
                finally { m_Boundary.Dispose(); }
            }
        }
    }
}
